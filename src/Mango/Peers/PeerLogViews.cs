using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Mango.Logging;
using Microsoft.AspNetCore.Http.Features;

namespace Mango.Peers;

internal sealed partial class PeerNetwork
{
    private readonly SemaphoreSlim logExports = new(1);
    private static readonly JsonSerializerOptions ExportJson = new(Json) { WriteIndented = false };

    private async Task<object> ReadLogViewAsync(HttpRequest request, DateOnly? requested, string? key, string? source, int limit,
        CancellationToken cancellation)
    {
        if (key?.Length > 120 || source?.Length > 64)
            throw new PeerFailure(400, "The log filter is too long.");
        var config = Logs.Configuration;
        var day = requested ?? Today(config.Policy.TimeZone);
        var window = LogWindowFor(day, config.Policy.TimeZone);
        var snapshot = Snapshot;
        CollectionJob? job;
        lock (logCollectionSync)
            job = logJob;
        var running = job is { Work.IsCompleted: false };
        LogCollection? collected = null;
        LogSource[] coverage = [];
        var heads = new SortedSet<(DateTimeOffset Time, Guid Id)>();
        var groupTimes = new Dictionary<Guid, DateTimeOffset>();
        var events = new PriorityQueue<LogEntry, (DateTimeOffset, Guid)>();
        var details = new Dictionary<Guid, List<LogEntry>>();
        var keys = new Dictionary<string, Usage>(StringComparer.Ordinal);
        var sources = new Dictionary<string, Usage>(StringComparer.Ordinal);
        var requests = 0;
        var attempts = 0;
        var moreRequests = false;
        bool Matches(LogEntry entry) =>
            (string.IsNullOrEmpty(key) || entry.KeyName?.Contains(key, StringComparison.OrdinalIgnoreCase) == true) &&
            (string.IsNullOrEmpty(source) || entry.Source?.Address?.Contains(source, StringComparison.OrdinalIgnoreCase) == true);
        static (DateTimeOffset, Guid) SortKey(LogEntry entry) => (entry.CompletedAt ?? entry.At, entry.Id);
        if (Logs.Available(config.Epoch))
        {
            collected = await Logs.ReadCollectionAsync(config.Epoch, day, config.Policy.TimeZone, cancellation);
            coverage = await CoverageAsync(config, window, snapshot, collected, cancellation);
            await foreach (var entry in LogEntriesAsync(config, window, cancellation))
            {
                if (!Matches(entry))
                    continue;
                if (entry.Kind == LogKind.Request)
                {
                    requests++;
                    AddKeyUsage(keys, entry);
                    AddUsage(sources, entry.Source?.Address ?? "Unknown", entry);
                }
                if (entry.Kind == LogKind.Attempt)
                    attempts++;
                if (entry.Kind is not (LogKind.Request or LogKind.Attempt))
                {
                    events.Enqueue(entry, SortKey(entry));
                    if (events.Count > 80)
                        events.Dequeue();
                    continue;
                }

                var id = entry.Request ?? entry.Id;
                var time = entry.CompletedAt ?? entry.At;
                if (groupTimes.TryGetValue(id, out var earlier))
                {
                    if (time <= earlier)
                        continue;
                    heads.Remove((earlier, id));
                }
                heads.Add((time, id));
                groupTimes[id] = time;
                if (heads.Count > limit)
                {
                    var oldest = heads.Min;
                    heads.Remove(oldest);
                    groupTimes.Remove(oldest.Id);
                    moreRequests = true;
                }
            }
            if (heads.Count != 0)
            {
                foreach (var head in heads)
                    details.Add(head.Id, []);
                await foreach (var entry in LogEntriesAsync(config, window, cancellation))
                    if (entry.Kind is LogKind.Request or LogKind.Attempt && Matches(entry) &&
                        details.TryGetValue(entry.Request ?? entry.Id, out var group))
                        group.Add(entry);
            }
        }
        var result = new
        {
            Settings = config.Policy, Day = day, Today = Today(config.Policy.TimeZone), window.Start, window.End,
            CanManage = snapshot.Records.Identity is null || HasAdmin(snapshot, AdminHeader(request)),
            Collection = new { CollectedAt = collected?.CollectedAt, Collector = collected?.Collector,
                Running = running, RunningDay = running ? job?.Day : null,
                Error = Volatile.Read(ref logJobError), Sources = coverage },
            Store = Logs.Status, Clear = LogClearView(snapshot),
            Requests = requests, Attempts = attempts, Capped = false,
            ByKey = keys.Values.OrderByDescending(item => item.Requests).ToArray(),
            BySource = sources.Values.OrderByDescending(item => item.Requests).ToArray(),
            MoreRequests = moreRequests && limit < 10_000,
            Entries = heads.Reverse().SelectMany(head => details[head.Id].OrderByDescending(SortKey))
                .Concat(events.UnorderedItems.Select(item => item.Element).OrderByDescending(SortKey)).ToArray()
        };
        if (Logs.Configuration.Epoch != config.Epoch)
            throw new PeerFailure(409, "Log history was cleared while reading. Refresh the view.");
        return result;
    }

    private async Task<object> ReadKeyUsageAsync(DateOnly from, DateOnly through, CancellationToken cancellation)
    {
        if (from > through || through.DayNumber - from.DayNumber >= 365)
            throw new PeerFailure(400, "Choose a range of 1–365 days.");
        var config = Logs.Configuration;
        var zone = config.Policy.TimeZone;
        var keys = new Dictionary<string, Usage>(StringComparer.Ordinal);
        var partialDays = 0;
        var snapshot = Snapshot;
        for (var day = from; day <= through; day = day.AddDays(1))
        {
            var window = LogWindowFor(day, zone);
            if (!Logs.Available(config.Epoch)) throw new PeerFailure(409, "Log history is unavailable. Refresh and retry.");
            var collection = await Logs.ReadCollectionAsync(config.Epoch, day, zone, cancellation);
            var coverage = await CoverageAsync(config, window, snapshot, collection, cancellation);
            if (coverage.Any(source => source.Coverage != LogCoverage.Received || source.Shortened || source.Dropped))
                partialDays++;
            await foreach (var entry in LogEntriesAsync(config, window, cancellation))
                if (entry.Kind == LogKind.Request) AddKeyUsage(keys, entry);
        }
        if (Logs.Configuration.Epoch != config.Epoch)
            throw new PeerFailure(409, "Log history changed. Refresh and retry.");
        return new { From = from, Through = through, TimeZone = zone, PartialDays = partialDays,
            ByKey = keys.Values.OrderByDescending(row => row.Requests).ToArray() };
    }

    private sealed class Usage(string name, Guid? key = null)
    {
        public string Name { get; } = name;
        public Guid? Key { get; } = key;
        public int Requests { get; set; }
        public long BytesIn { get; set; }
        public long BytesOut { get; set; }
        public long PromptTokens { get; set; }
        public long OutputTokens { get; set; }
        public int MissingCounts { get; set; }
    }

    private static void AddKeyUsage(Dictionary<string, Usage> values, LogEntry entry) =>
        AddUsage(values, entry.KeyName ?? "Local session", entry, entry.Key);

    private static void AddUsage(Dictionary<string, Usage> values, string name, LogEntry entry, Guid? key = null)
    {
        var id = key?.ToString("N") ?? ":" + name;
        if (!values.TryGetValue(id, out var row))
        {
            if (key is not null || values.Count < 512) values[id] = row = new(name, key);
            else if (!values.TryGetValue("", out row)) values[""] = row = new("Other");
        }
        row.Requests++;
        row.BytesIn += entry.RequestBytes ?? 0;
        row.BytesOut += entry.ResponseBytes ?? 0;
        var prompt = entry.PromptTokens ?? entry.Usage?.PromptTokens;
        var output = entry.OutputTokens ?? entry.Usage?.OutputTokens;
        row.PromptTokens += prompt ?? 0;
        row.OutputTokens += output ?? 0;
        if (prompt is null || output is null) row.MissingCounts++;
    }

    private async Task<LogSource[]> CoverageAsync(LogConfiguration config, LogWindow window, PeerSnapshot snapshot,
        LogCollection? collected, CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        var local = await Logs.ReadPageAsync(config.Epoch, window, config.Node, 0, cancellation);
        var sources = snapshot.Others.Select(peer => collected?.Sources.FirstOrDefault(source => source.Node == peer.Id) ??
            new LogSource(peer.Id, peer.Name, LogCoverage.Unavailable, 0, now)).ToList();
        sources.Insert(0, new(config.Node, config.Name ?? "This host", local.Coverage, local.Watermark, now, local.Shortened, local.Dropped));
        if (config.Node != Guid.Empty)
        {
            var prior = await Logs.ReadPageAsync(config.Epoch, window, Guid.Empty, 0, cancellation);
            if (prior.Entries.Length != 0)
                sources.Add(new(Guid.Empty, "Standalone history on this host", prior.Coverage, prior.Watermark, now, prior.Shortened, prior.Dropped));
        }
        return sources.ToArray();
    }

    private async IAsyncEnumerable<LogEntry> LogEntriesAsync(LogConfiguration config, LogWindow window,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        foreach (var node in Logs.AggregateNodes(window).Prepend(Guid.Empty).Prepend(config.Node).Distinct())
        {
            long after = 0;
            while (true)
            {
                var page = await Logs.ReadPageAsync(config.Epoch, window, node, after, cancellation, pageSize: 512);
                foreach (var entry in page.Entries)
                    yield return entry;
                if (!page.More)
                    break;
                after = page.Watermark;
                await Task.Yield();
            }
        }
    }

    private async Task ExportLogsAsync(DateOnly day, HttpContext context)
    {
        if (!logExports.Wait(0))
        {
            context.Response.StatusCode = 429;
            return;
        }
        var cancellation = context.RequestAborted;
        try
        {
            var config = Logs.Configuration;
            var window = LogWindowFor(day, config.Policy.TimeZone);
            bool collecting;
            lock (logCollectionSync)
                collecting = logJob is { Work.IsCompleted: false } job && job.Day == day;
            var collected = await Logs.ReadCollectionAsync(config.Epoch, day, config.Policy.TimeZone, cancellation);
            var coverage = await CoverageAsync(config, window, Snapshot, collected, cancellation);
            context.Response.ContentType = "application/zip";
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"mango-logs-{day:yyyy-MM-dd}.zip\"";
            context.Response.Headers.CacheControl = "no-store";
            // ZIP finalizes compressed entries synchronously even when their writes are asynchronous.
            if (context.Features.Get<IHttpBodyControlFeature>() is { } body)
                body.AllowSynchronousIO = true;
            await using var zip = await ZipArchive.CreateAsync(context.Response.Body, ZipArchiveMode.Create, leaveOpen: true,
                entryNameEncoding: Encoding.UTF8, cancellationToken: cancellation);
            var records = 0;
            var incomplete = 0;
            await using (var stream = await zip.CreateEntry("records.ndjson", CompressionLevel.Fastest).OpenAsync(cancellation))
                await foreach (var entry in LogEntriesAsync(config, window, cancellation))
                {
                    await JsonSerializer.SerializeAsync(stream, entry, ExportJson, cancellation);
                    await stream.WriteAsync("\n"u8.ToArray(), cancellation);
                    records++;
                }
            await foreach (var entry in LogEntriesAsync(config, window, cancellation))
            {
                if (entry.Input is { } input &&
                    !await WriteZipPayloadAsync(zip, config, window, entry, input, response: false, cancellation))
                    incomplete++;
                if (entry.Output is { } output &&
                    !await WriteZipPayloadAsync(zip, config, window, entry, output, response: true, cancellation))
                    incomplete++;
            }
            await using var manifest = await zip.CreateEntry("manifest.json", CompressionLevel.Fastest).OpenAsync(cancellation);
            await JsonSerializer.SerializeAsync(manifest, new
            {
                Day = day, TimeZone = config.Policy.TimeZone, window.Start, window.End, Coverage = coverage,
                Complete = !collecting && coverage.All(source => source.Coverage == LogCoverage.Received && !source.Shortened && !source.Dropped) &&
                    incomplete == 0,
                Records = records, IncompletePayloads = incomplete, Collecting = collecting, Store = Logs.Status,
                Collector = collected?.Collector, CollectedAt = collected?.CollectedAt,
                PayloadNotice = "Payloads can contain private model content. A missing file may have expired, been evicted, or failed capture."
            }, ExportJson, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is PeerFailure or IOException or UnauthorizedAccessException or JsonException)
        {
            if (context.Response.HasStarted)
                context.Abort();
            else
            {
                context.Response.StatusCode = error is PeerFailure failure ? failure.Status : 500;
                await context.Response.WriteAsJsonAsync(new { error = "Mango could not export this log history." }, cancellation);
            }
        }
        finally { logExports.Release(); }
    }

    private async Task<bool> WriteZipPayloadAsync(ZipArchive zip, LogConfiguration config, LogWindow window, LogEntry entry,
        LogPayload payload, bool response, CancellationToken cancellation)
    {
        if (payload.Stored <= 0)
            return payload.Exact && payload.Bytes == 0;
        var request = new LogPayloadTransfer(config.Epoch, window.Day, config.Policy.TimeZone, entry.Node, entry.Id,
            entry.At, entry.Sequence, response, 0);
        var chunk = await Logs.ReadChunkAsync(request, window, cancellation);
        if (chunk is null)
            return false;
        var kind = response ? "response" : "request";
        var zipEntry = zip.CreateEntry($"payloads/{entry.Id:N}-{kind}.bin", CompressionLevel.Fastest);
        await using var stream = await zipEntry.OpenAsync(cancellation);
        long copied = 0;
        while (chunk is not null)
        {
            await stream.WriteAsync(chunk.Data, cancellation);
            copied += chunk.Data.Length;
            if (copied >= chunk.Length)
                break;
            chunk = await Logs.ReadChunkAsync(request with { Offset = copied }, window, cancellation);
        }
        return payload.Exact && copied == payload.Stored;
    }
}
