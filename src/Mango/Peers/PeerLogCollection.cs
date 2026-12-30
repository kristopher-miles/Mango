using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Mango.Logging;
using Mango.Providers;

namespace Mango.Peers;

internal sealed partial class PeerNetwork
{
    private static readonly TimeSpan SourceTransferBudget = TimeSpan.FromSeconds(135);
    private static readonly TimeSpan LogCatchUpInterval = TimeSpan.FromMinutes(15);
    private readonly object logCollectionSync = new();
    private readonly SemaphoreSlim logTransferSlots = new(2);
    private CollectionJob? logJob;
    private string? logJobError;
    private sealed record CollectionJob(DateOnly Day, Task<LogCollection?> Work);
    private sealed record CollectDay(DateOnly Day);

    public void MapLocalLogs(RouteGroupBuilder local)
    {
        var routes = local.MapGroup("/logs");
        routes.MapGet("/usage", (DateOnly from, DateOnly through, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => ReadKeyUsageAsync(from, through, token)));
        routes.MapGet("", (DateOnly? day, string? key, string? source, int? limit, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => ReadLogViewAsync(context.Request, day, key, source, Math.Clamp(limit ?? 80, 1, 10000), token)));
        routes.MapGet("/collection", () =>
        {
            lock (logCollectionSync)
                return new { Running = logJob is { Work.IsCompleted: false } };
        });
        routes.MapPut("/settings", (LogSettingsUpdate update, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => SetLogPolicyAsync(context.Request, update, token)));
        routes.MapPost("/clear", (LogClearRequest input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => ClearLogsAsync(context.Request, input.Confirm, token)));
        routes.MapPost("/collect", (CollectDay input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, _ =>
            {
                LogWindowFor(input.Day, Logs.Configuration.Policy.TimeZone);
                var job = StartLogCollection(input.Day, manual: true);
                context.Response.StatusCode = 202;
                return Task.FromResult(new { job.Day, Running = !job.Work.IsCompleted });
            }));
        routes.MapGet("/export", (DateOnly day, HttpContext context) => ExportLogsAsync(day, context));
    }

    public void MapPeerLogs(RouteGroupBuilder peer)
    {
        var routes = peer.MapGroup("/logs");
        routes.MapPost("/page", (LogTransfer input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => TransferPageAsync(input, token)));
        routes.MapPost("/payload", (LogPayloadTransfer input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token => TransferPayloadAsync(input, token)));
        routes.MapPost("/coverage", (LogTransfer input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, token =>
            {
                VerifyLogTransfer(input.Epoch, input.Day, input.TimeZone);
                return Logs.ReadCollectionAsync(input.Epoch, input.Day, input.TimeZone, token);
            }));
        routes.MapPost("/collect", (LogTransfer input, HttpContext context) =>
            PeerRoutes.HandleAsync(context, async token =>
            {
                _ = VerifyLogTransfer(input.Epoch, input.Day, input.TimeZone);
                var job = StartLogCollection(input.Day, manual: true);
                if (job.Day != input.Day)
                    return new LogCollection(input.Epoch, input.Day, input.TimeZone, Snapshot.Self?.Id ?? Guid.Empty, clock.GetUtcNow(), []);
                return await job.Work.WaitAsync(token) ??
                    new LogCollection(input.Epoch, input.Day, input.TimeZone, Snapshot.Self?.Id ?? Guid.Empty, clock.GetUtcNow(), []);
            }));
    }

    private async Task<LogPage> TransferPageAsync(LogTransfer input, CancellationToken cancellation)
    {
        if (input.After < 0 || input.Node == Guid.Empty)
            throw new PeerFailure(400, "The log watermark is invalid.");
        var window = VerifyLogTransfer(input.Epoch, input.Day, input.TimeZone);
        if (!logTransferSlots.Wait(0))
            return new(LogCoverage.Error, [], input.After, false);
        try { return await Logs.ReadPageAsync(input.Epoch, window, input.Node, input.After, cancellation); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(LogCoverage.Error, [], input.After, false);
        }
        finally { logTransferSlots.Release(); }
    }

    private async Task<LogChunk?> TransferPayloadAsync(LogPayloadTransfer input, CancellationToken cancellation)
    {
        if (input.Event == Guid.Empty || input.Node == Guid.Empty || input.Sequence <= 0 || input.Offset < 0)
            throw new PeerFailure(400, "The requested log payload is invalid.");
        var window = VerifyLogTransfer(input.Epoch, input.Day, input.TimeZone);
        if (!logTransferSlots.Wait(0))
            return null;
        try { return await Logs.ReadChunkAsync(input, window, cancellation); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        finally { logTransferSlots.Release(); }
    }

    private LogWindow VerifyLogTransfer(LogEpoch epoch, DateOnly day, string zone)
    {
        var config = Logs.Configuration;
        if (!Ready || !IsMember || !Logs.Available(epoch) || zone != config.Policy.TimeZone)
            throw new PeerFailure(409, "Synchronize the shared log configuration before collecting.");
        return LogWindowFor(day, zone);
    }

    private static LogWindow LogWindowFor(DateOnly day, string zone)
    {
        if (day.Year is < 2000 or > 9997 || LogPolicy.Zone(zone) is not { } timezone)
            throw new PeerFailure(400, "Select a valid day in the configured timezone.");
        return LogWindow.For(day, timezone);
    }

    private DateOnly Today(string zone) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(clock.GetUtcNow(), LogPolicy.Zone(zone)!).DateTime);

    private CollectionJob StartLogCollection(DateOnly day, bool manual)
    {
        lock (logCollectionSync)
        {
            if (logJob is { Work.IsCompleted: false } running)
                return running;
            Volatile.Write(ref logJobError, null);
            var job = Task.Run(() => CollectLogsAsync(day, manual, stopping.Token));
            return logJob = new(day, job);
        }
    }

    private async Task RunLogDaysAsync(CancellationToken cancellation)
    {
        var nextCatchUp = clock.GetUtcNow();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var zone = Logs.Configuration.Policy.TimeZone;
                var midnight = LogWindowFor(Today(zone), zone).End;
                var due = nextCatchUp < midnight ? nextCatchUp : midnight;
                var wait = due - clock.GetUtcNow();
                if (wait > TimeSpan.Zero && await WaitForWakeAsync(logSchedule, wait, cancellation))
                {
                    nextCatchUp = clock.GetUtcNow();
                    continue;
                }
                var retry = await CatchUpLogsAsync(cancellation);
                nextCatchUp = retry ? clock.GetUtcNow() + LogCatchUpInterval : DateTimeOffset.MaxValue;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    internal async Task<bool> CatchUpLogsAsync(CancellationToken cancellation)
    {
        var config = Logs.Configuration;
        var snapshot = Snapshot;
        if (!await Logs.PrepareAsync(cancellation) || !Logs.Available(config.Epoch))
            return true;
        if (snapshot.Self is not { } self || !IsMember)
            return false;
        if (!Ready)
            return true;

        var zone = config.Policy.TimeZone;
        var today = Today(zone);
        var epochStart = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(self.Joined.Time, config.Epoch.Generation?.Time ?? 0));
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(epochStart, LogPolicy.Zone(zone)!).DateTime);
        var retained = today.AddDays(-config.Policy.RawDays);
        if (retained > firstDay)
            firstDay = retained;
        var nodes = snapshot.Nodes.Values.Where(node => !node.Removed).Select(node => node.Id).ToHashSet();
        var now = clock.GetUtcNow();
        var waiting = false;
        try
        {
            DateOnly? selected = null;
            var lastAttempt = DateTimeOffset.MaxValue;
            for (var day = today.AddDays(-1); day >= firstDay; day = day.AddDays(-1))
            {
                var previous = await Logs.ReadCollectionAsync(config.Epoch, day, zone, cancellation);
                if (previous is null || previous.CollectedAt < LogWindowFor(day, zone).End)
                {
                    selected = day;
                    break;
                }
                if (nodes.All(id => previous.Sources.Any(source => source.Node == id &&
                    source.Coverage is LogCoverage.Received or LogCoverage.Off or LogCoverage.BeyondRetention)))
                    continue;
                waiting = true;
                if (now - previous.CollectedAt >= LogCatchUpInterval && previous.CollectedAt < lastAttempt)
                {
                    selected = day;
                    lastAttempt = previous.CollectedAt;
                }
            }
            if (selected is not { } pending)
                return waiting;
            var job = StartLogCollection(pending, manual: false);
            if (job.Day != pending)
                return true;
            var result = await job.Work.WaitAsync(cancellation) ??
                await Logs.ReadCollectionAsync(config.Epoch, pending, zone, cancellation);
            return result?.Collector == config.Node;
        }
        catch (Exception error) when (error is PeerFailure or IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private async Task StopLogCollectionAsync()
    {
        CollectionJob? job;
        lock (logCollectionSync)
            job = logJob;
        if (job is not null)
            await job.Work;
        logTransferSlots.Dispose();
        logSchedule.Dispose();
    }

    private async Task<LogCollection?> CollectLogsAsync(DateOnly day, bool manual, CancellationToken cancellation)
    {
        var config = Logs.Configuration;
        var snapshot = Snapshot;
        var window = LogWindowFor(day, config.Policy.TimeZone);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            await Logs.PrepareAsync(token);
            if (!Logs.Available(config.Epoch))
                return null;
            var previous = await Logs.ReadCollectionAsync(config.Epoch, day, config.Policy.TimeZone, token);
            var all = snapshot.Nodes.Values.Where(node => !node.Removed).OrderBy(node => node.Joined).ThenBy(node => node.Id).ToArray();
            if (snapshot.Self is { } self && Ready)
                foreach (var lower in all.TakeWhile(node => node.Id != self.Id))
                {
                    if (await SendAsync<object>(snapshot, lower, "ping", null, token, refresh: true) is not { Authenticated: true })
                        continue;
                    if (!manual)
                        return previous;
                    var request = new LogTransfer(config.Epoch, day, config.Policy.TimeZone, lower.Id, 0);
                    using var forwarding = CallDeadline(token, TimeSpan.FromSeconds(30));
                    PeerReply<LogCollection>? remote = null;
                    try
                    {
                        remote = await SendAsync<LogCollection>(snapshot, lower, "logs/collect", request, forwarding.Token,
                            timeout: TimeSpan.FromSeconds(30));
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && forwarding.IsCancellationRequested) { }
                    if (remote?.Body is { } collection && collection.Epoch == config.Epoch && collection.Day == day &&
                        collection.TimeZone == config.Policy.TimeZone && collection.Sources is { Length: > 0 and <= PeerLimits.Nodes })
                        return await CopyCollectionAsync(config, window, snapshot, lower, previous, collection, token);
                    break;
                }

            var sources = all.Select(node => (node.Id, node.Name, Peer: node.Id == config.Node ? null : node)).ToList();
            if (sources.All(item => item.Id != config.Node))
                sources.Insert(0, (config.Node, config.Name ?? "This host", null));
            var coverage = sources.Select(item => new LogSource(item.Id, item.Name, LogCoverage.Unavailable,
                PreviousWatermark(previous, item.Id), clock.GetUtcNow())).ToArray();
            var result = new LogCollection(config.Epoch, day, config.Policy.TimeZone, config.Node, clock.GetUtcNow(), coverage);
            await Logs.SaveCollectionAsync(result, token);
            for (var i = 0; i < sources.Count; i++)
            {
                var source = sources[i];
                coverage[i] = await CollectSourceAsync(config, window, snapshot, source.Peer, coverage[i], token,
                    SourceTransferBudget / sources.Count);
                await Logs.SaveCollectionAsync(result, token);
            }
            if (coverage.Any(item => item.Coverage is LogCoverage.Unavailable or LogCoverage.Error))
                await MergeCachedCollectionsAsync(config, window, snapshot, result, token);
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!cancellation.IsCancellationRequested)
                Volatile.Write(ref logJobError, "The collection time limit was reached. Available records remain saved.");
        }
        catch (Exception error) when (error is PeerFailure or IOException or UnauthorizedAccessException or JsonException)
        {
            Volatile.Write(ref logJobError, "Mango could not finish this collection. Available records remain saved.");
        }
        return null;
    }

    private async Task MergeCachedCollectionsAsync(LogConfiguration config, LogWindow window, PeerSnapshot snapshot,
        LogCollection local, CancellationToken cancellation)
    {
        var cached = new List<(PeerNode Peer, LogCollection Collection)>();
        foreach (var source in local.Sources.Where(item => item.Coverage is LogCoverage.Received or LogCoverage.Off))
        {
            if (source.Node == config.Node || !snapshot.Nodes.TryGetValue(source.Node, out var peer))
                continue;
            var request = new LogTransfer(config.Epoch, window.Day, config.Policy.TimeZone, peer.Id, 0);
            var reply = await SendAsync<LogCollection>(snapshot, peer, "logs/coverage", request, cancellation);
            if (reply?.Body is { } collection && collection.Epoch == config.Epoch && collection.Day == window.Day &&
                collection.TimeZone == config.Policy.TimeZone && collection.Sources is { Length: <= PeerLimits.Nodes })
                cached.Add((peer, collection));
        }
        for (var i = 0; i < local.Sources.Length; i++)
        {
            var unavailable = local.Sources[i];
            if (unavailable.Coverage is not (LogCoverage.Unavailable or LogCoverage.Error))
                continue;
            var candidate = cached.Select(item => (item.Peer, Source: item.Collection.Sources.FirstOrDefault(source =>
                    source?.Node == unavailable.Node && source.Watermark > 0)))
                .Where(item => item.Source is not null).OrderByDescending(item => item.Source!.Watermark).FirstOrDefault();
            if (candidate.Source is null)
                continue;
            var fetched = await CollectSourceAsync(config, window, snapshot, candidate.Peer, unavailable with { Watermark = 0 }, cancellation);
            if (fetched.Watermark > 0)
            {
                local.Sources[i] = unavailable with { FromCache = true, Shortened = fetched.Shortened, Dropped = fetched.Dropped };
                await Logs.SaveCollectionAsync(local, cancellation);
            }
        }
    }

    private async Task<LogCollection> CopyCollectionAsync(LogConfiguration config, LogWindow window, PeerSnapshot snapshot,
        PeerNode collector, LogCollection? previous, LogCollection remote, CancellationToken cancellation)
    {
        var nodes = snapshot.Nodes;
        var offered = remote.Sources.Where(source => source is not null && nodes.ContainsKey(source.Node))
            .DistinctBy(source => source.Node).ToArray();
        var sources = offered.Select(source => source with
            {
                Name = nodes[source.Node].Name, Watermark = PreviousWatermark(previous, source.Node),
                Coverage = source.Coverage is LogCoverage.Received or LogCoverage.Off ? LogCoverage.Unavailable : source.Coverage
            }).ToArray();
        var copy = remote with { Sources = sources };
        await Logs.SaveCollectionAsync(copy, cancellation);
        for (var i = 0; i < sources.Length; i++)
        {
            var source = offered[i];
            var budget = SourceTransferBudget / sources.Length;
            if (source.Node == config.Node)
                sources[i] = await CollectSourceAsync(config, window, snapshot, null, sources[i], cancellation, budget);
            else if (source.Coverage is LogCoverage.Received or LogCoverage.Off || source.Watermark > 0)
            {
                var fetched = await CollectSourceAsync(config, window, snapshot, collector, sources[i], cancellation, budget);
                sources[i] = fetched with { Coverage = fetched.Coverage == LogCoverage.Received ? source.Coverage : fetched.Coverage };
            }
            await Logs.SaveCollectionAsync(copy, cancellation);
        }
        return copy;
    }

    private async Task<LogSource> CollectSourceAsync(LogConfiguration config, LogWindow window, PeerSnapshot snapshot,
        PeerNode? peer, LogSource source, CancellationToken cancellation, TimeSpan? budget = null)
    {
        using var slice = budget is { } limit ? CallDeadline(cancellation, limit) : null;
        var token = slice?.Token ?? cancellation;
        var after = source.Watermark;
        var coverage = LogCoverage.Received;
        var limited = source.Shortened;
        var dropped = source.Dropped;
        try
        {
            while (Logs.Available(config.Epoch))
            {
                token.ThrowIfCancellationRequested();
                var request = new LogTransfer(config.Epoch, window.Day, config.Policy.TimeZone, source.Node, after);
                var page = peer is null ? await Logs.ReadPageAsync(config.Epoch, window, source.Node, after, token, rawOnly: true) :
                    (await SendAsync<LogPage>(snapshot, peer, "logs/page", request, token, refresh: true))?.Body;
                if (page is null)
                {
                    coverage = LogCoverage.Unavailable;
                    break;
                }
                if (!ValidPage(page, source.Node, window, after))
                {
                    coverage = LogCoverage.Error;
                    break;
                }
                coverage = page.Coverage;
                limited |= page.Shortened;
                dropped |= page.Dropped;
                if (peer is not null)
                {
                    foreach (var entry in page.Entries)
                    {
                        await CopyPayloadAsync(config, window, snapshot, peer, entry, response: false, token);
                        await CopyPayloadAsync(config, window, snapshot, peer, entry, response: true, token);
                    }
                    await Logs.ImportAsync(config.Epoch, source.Node, page.Entries, token);
                }
                else
                    await Logs.ImportAsync(config.Epoch, source.Node, page.Entries, token, metadataOnly: true);
                after = page.Watermark;
                if (!page.More)
                    break;
                await Task.Delay(25, token);
            }
        }
        catch (OperationCanceledException) when (slice?.IsCancellationRequested == true && !cancellation.IsCancellationRequested)
        {
            coverage = LogCoverage.Error;
        }
        catch (Exception error) when (error is PeerFailure or IOException or UnauthorizedAccessException or JsonException)
        {
            coverage = LogCoverage.Error;
        }
        return source with { Coverage = coverage, Watermark = after, ObservedAt = clock.GetUtcNow(), Shortened = limited, Dropped = dropped };
    }

    private static bool ValidPage(LogPage page, Guid node, LogWindow window, long after)
    {
        if (!Enum.IsDefined(page.Coverage) || page.Entries is not { Length: <= LogStore.PageSize })
            return false;
        foreach (var entry in page.Entries)
        {
            if (entry is null || entry.Id == Guid.Empty || entry.Node != node || !Enum.IsDefined(entry.Kind) ||
                entry.At < window.Start || entry.At >= window.End || entry.Sequence <= after ||
                entry.Routes is { Length: > MaxDestinations } || entry.Reason is { Length: > 600 } ||
                entry.Routing is { Valid: false } ||
                entry.Input?.Stored is < 0 or > ProviderLimits.MaxRequestBytes ||
                entry.Output?.Stored is < 0 or > ProviderLimits.MaxRequestBytes)
                return false;
            after = entry.Sequence;
        }
        return after == page.Watermark && (!page.More || page.Entries.Length > 0);
    }

    private async Task CopyPayloadAsync(LogConfiguration config, LogWindow window, PeerSnapshot snapshot, PeerNode peer,
        LogEntry entry, bool response, CancellationToken cancellation)
    {
        var payload = response ? entry.Output : entry.Input;
        if (payload is not { Stored: > 0 } || entry.At < clock.GetUtcNow().AddDays(-config.Policy.RawDays))
            return;
        long offset = 0;
        while (offset < payload.Stored && Logs.Available(config.Epoch))
        {
            var request = new LogPayloadTransfer(config.Epoch, window.Day, config.Policy.TimeZone, entry.Node, entry.Id,
                entry.At, entry.Sequence, response, offset);
            var reply = (await SendAsync<LogChunk>(snapshot, peer, "logs/payload", request, cancellation))?.Body;
            if (reply is not { Data.Length: > 0 and <= LogStore.ChunkBytes } || reply.Length > payload.Stored ||
                offset + reply.Data.Length > reply.Length ||
                !await Logs.StageChunkAsync(config.Epoch, entry.Id, response, offset, reply.Data, cancellation))
                return;
            offset += reply.Data.Length;
            await Task.Delay(25, cancellation);
        }
    }

    private static long PreviousWatermark(LogCollection? previous, Guid node) =>
        previous?.Sources.FirstOrDefault(source => source.Node == node)?.Watermark ?? 0;

    private sealed record LogClearRequest(bool Confirm);
}
