using Mango.Host;
using Mango.Logging;
using Mango.Providers;
using Mango.Resources;
using Mango.Scheduling;

namespace Mango.Peers;

internal sealed record ActivityRequest(Guid Id, Guid Origin, string Model, string State, DateTimeOffset At,
    int? PromptTokens, int? OutputTokens);

internal sealed record NodeActivity(Guid Id, string Name, LocalRole Role, bool Accepting, DateTimeOffset ObservedAt,
    int ClientsLast10Minutes, string[] ModelsLast10Minutes, bool HistoryTruncated, DateTimeOffset? LastServedAt,
    int? FirstClassRating, string[] RecentModels, DeviceHeadroom[] Vram, bool? HasSpareVram,
    int Waiting, int Running, int ServingSlots, int AvailableSlots, string[] LoadedModels,
    long? PromptTokensLast10Minutes, long? OutputTokensLast10Minutes, ActivityRequest[] Requests, string? PauseReason);

internal sealed partial class PeerNetwork
{
    private const int NetworkHistoryLimit = 16384;
    private static readonly TimeSpan NetworkHistoryWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OpenWindow = TimeSpan.FromMinutes(5);
    private readonly Queue<NetworkService> networkServices = new();
    private readonly SemaphoreSlim statisticsQueries = new(4);
    private DateTimeOffset? networkHistoryDroppedAt;
    private (LogEpoch Epoch, Task<(LogEntry[] Entries, bool Truncated)> Read)? statisticsArchive;

    private sealed record NetworkService(Guid Request, Guid Origin, string Model, DateTimeOffset At,
        Guid? Key, string? Source, int? PromptTokens, int? OutputTokens);

    // The caller holds routing and has already established that this attempt completed.
    private void RecordNetworkService(Guid origin, AttemptTicket ticket, InferenceRequest payload, InferenceAccess access,
        AttemptReply result)
    {
        var now = clock.GetUtcNow();
        while (networkServices.Count > 3 && networkServices.Peek().At <= now - NetworkHistoryWindow)
            networkServices.Dequeue();
        if (networkServices.Count >= NetworkHistoryLimit)
            networkHistoryDroppedAt = networkServices.Dequeue().At;
        var model = providers.View.Models.FirstOrDefault(item => item.Id == ticket.Deployment);
        networkServices.Enqueue(new(ticket.Request, origin, ActivityModelName(model, payload.Alias), now, access.KeyId,
            ticket.Source?.Address, result.Timing?.PromptTokens ?? payload.Usage.PromptTokens,
            result.Timing?.OutputTokens ?? payload.Usage.OutputTokens));
    }

    internal async Task<NodeActivity> ReadNodeActivityAsync(bool detail, CancellationToken cancellation)
    {
        var snapshot = Snapshot;
        var local = snapshot.Self;
        var now = clock.GetUtcNow();
        var cutoff = now - NetworkHistoryWindow;
        var view = providers.View;
        var localModels = view.Models.ToDictionary(model => model.Id, StringComparer.Ordinal);
        var ratings = new ModelRatings(snapshot, localModels);
        var role = settings.Value.Role;
        var protection = providers.Resources;
        var accepting = role == LocalRole.Contributor && !serving.Draining && protection is not { ServingAllowed: false } &&
            (snapshot.Records.Identity is null || Ready && local is not null);
        var eligible = LocalRatedModels(view).ToArray();
        var highest = eligible.Select(item => ratings.FirstClassRating(item)).Max();
        var top = eligible.Select(item => (Name: ActivityModelName(item), Rating: ratings.HighestRating(item)))
            .Where(item => item.Rating.HasValue).OrderByDescending(item => item.Rating)
            .ThenBy(item => item.Name, StringComparer.Ordinal).Select(item => item.Name).Distinct(StringComparer.Ordinal).Take(3).ToArray();
        var currentWork = serving.Activity().Where(item => item.Finished is null).ToArray();
        var counts = serving.Counts;
        NetworkService[] memory;
        bool truncated;
        int ingressWaiting;
        lock (routing)
        {
            memory = networkServices.ToArray();
            truncated = networkHistoryDroppedAt > cutoff;
            ingressWaiting = ingress.Values.Count(item => item.Attempts.Count == 0);
        }

        var log = Logs.Configuration;
        var logging = log.Policy.Mode != RequestLogMode.Off && Logs.Available(log.Epoch);
        var (retained, archiveTruncated) = logging ? await StatisticsArchiveAsync(log, cutoff, cancellation) : ([], false);
        if (LogConfigurationFor(Snapshot).Epoch != log.Epoch)
        {
            memory = [];
            retained = [];
        }
        var history = memory.Concat(retained.Select(entry => new NetworkService(entry.Request ?? entry.Id,
                entry.Ingress ?? Guid.Empty, ActivityModelName(localModels.GetValueOrDefault(entry.Deployment ?? ""), entry.Alias),
                entry.CompletedAt ?? entry.At, entry.Key, entry.Source?.Address, entry.PromptTokens, entry.OutputTokens)))
            .DistinctBy(item => item.Request).OrderByDescending(item => item.At).ToArray();
        var recent = history.Where(item => item.At > cutoff).ToArray();
        var active = currentWork.Where(item => item.State == AttemptState.Running).ToArray();
        var clients = recent.Select(item => (item.Key, item.Source, Ingress: item.Key is null && item.Source is null ? item.Origin : Guid.Empty))
            .Concat(active.Select(item => (item.Key, Source: item.Source.Address,
                Ingress: item.Key is null && item.Source.Address is null ? item.Origin : Guid.Empty))).Distinct().Count();
        var recentNames = logging ? history.Select(item => item.Model).Where(ProviderIdentity.PublicIdentifier).Take(3).ToArray() : [];
        var recentModels = recent.Select(item => item.Model)
            .Concat(active.Select(item => ActivityModelName(localModels.GetValueOrDefault(item.Deployment), item.Alias)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(ProviderLimits.MaxModels + 1).ToArray();
        var vram = protection?.ActivityHeadroom() ?? [];
        var slots = accepting ? eligible.Where(model => model.Instance is not null).Sum(model => Math.Clamp(model.Instance?.Slots ?? 1, 1, 128)) : 0;
        var availableSlots = accepting ? eligible.Where(model => model.Available).Sum(model => Math.Clamp(model.Instance?.Slots ?? 1, 1, 128)) : 0;
        var flows = detail ? currentWork.Select(item => new ActivityRequest(item.Request, item.Origin,
                ActivityModelName(localModels.GetValueOrDefault(item.Deployment), item.Alias),
                item.Loading ? "loading" : item.State == AttemptState.Running ? "running" : "waiting", item.Arrived,
                item.Usage.PromptTokens, item.Usage.OutputTokens))
            .Concat(recent.Take(24).Select(item => new ActivityRequest(item.Request, item.Origin, item.Model,
                "completed", item.At, item.PromptTokens, item.OutputTokens))).Take(128).ToArray() : [];
        return new(local?.Id ?? Guid.Empty, local?.Name ?? Environment.MachineName, role, accepting, now, clients,
            recentModels.Take(ProviderLimits.MaxModels).ToArray(),
            truncated || archiveTruncated || recentModels.Length > ProviderLimits.MaxModels, history.FirstOrDefault()?.At, highest,
            recentNames.Length > 0 ? recentNames : top, vram,
            vram.Any(gpu => gpu.AvailableBytes > 0) ? true : vram.Length > 0 && vram.All(gpu => gpu.AvailableBytes.HasValue) ? false : null,
            counts.Waiting + ingressWaiting, counts.Running, slots, availableSlots,
            detail ? view.Models.Where(model => model.Online && model.Instance is not null).Select(model => ActivityModelName(model))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : [],
            TokenTotal(recent.Select(item => item.PromptTokens)), TokenTotal(recent.Select(item => item.OutputTokens)), flows,
            accepting || role == LocalRole.Leech ? null : serving.Draining ? "Mango maintenance" : protection?.Status.Reason);
    }

    private async Task<(LogEntry[] Entries, bool Truncated)> StatisticsArchiveAsync(LogConfiguration log, DateTimeOffset cutoff,
        CancellationToken cancellation)
    {
        Task<(LogEntry[] Entries, bool Truncated)> read;
        lock (routing)
        {
            if (statisticsArchive is not { } archive || archive.Epoch != log.Epoch)
            {
                read = Task.Run(() => Logs.ReadRecentServingAsync(log, cutoff, stopping.Token), stopping.Token);
                statisticsArchive = (log.Epoch, read);
            }
            else
                read = archive.Read;
        }
        return await read.WaitAsync(cancellation);
    }

    private static long? TokenTotal(IEnumerable<int?> tokens)
    {
        var known = tokens.OfType<int>().ToArray();
        return known.Length == 0 ? null : known.Sum(value => (long)value);
    }

    private static string ActivityModelName(Deployment? model, string? fallback = null) =>
        model?.Alias ?? model?.ProviderIdentifiers.FirstOrDefault() ??
        (ProviderIdentity.PublicIdentifier(fallback) ? fallback! : model is null ? "Unknown model" : DisplayName(model.Model.DisplayName));

    private IEnumerable<Deployment> LocalRatedModels(CatalogView view) => view.Models.Where(model =>
        view.Endpoints.FirstOrDefault(endpoint => endpoint.Id == model.EndpointId) is { } endpoint &&
        model.Model.Operations.Any(operation => providers.Resources?.IsAvailable(model, endpoint, operation) ?? model.Eligible));

    private static bool FirstClass(NodeActivity node, int minimum) => node.Accepting && node.FirstClassRating >= minimum;

    private static bool OpenFirstClass(NodeActivity node, int minimum) => FirstClass(node, minimum) && node.Running == 0 &&
        (node.LastServedAt is null || node.LastServedAt <= node.ObservedAt - OpenWindow);

    public async Task<object> NetworkActivityAsync(CancellationToken cancellation)
    {
        var (nodes, missing) = await QueryStatisticsAsync("statistics?detail=true", token => ReadNodeActivityAsync(true, token), cancellation);
        var minimum = settings.Value.FirstClassMinimumRating;
        return new { ObservedAt = clock.GetUtcNow(), MinimumRating = minimum, Nodes = nodes, Missing = missing,
            FirstClassNodes = nodes.Count(node => FirstClass(node, minimum)), OpenFirstClassNodes = nodes.Count(node => OpenFirstClass(node, minimum)) };
    }

    public async Task<object> NetworkCapacityAsync(int? minimumRating, CancellationToken cancellation)
    {
        var minimum = minimumRating ?? settings.Value.FirstClassMinimumRating;
        if (minimum is < 1 or > 5)
            throw new PeerFailure(400, "The minimum first-class rating must be between 1 and 5.");
        var (nodes, missing) = await QueryStatisticsAsync("statistics", token => ReadNodeActivityAsync(false, token), cancellation);
        return new
        {
            ObservedAt = clock.GetUtcNow(), MinimumRating = minimum, WindowSeconds = 600, OpenAfterSeconds = 300,
            FirstClassNodes = nodes.Count(node => FirstClass(node, minimum)), OpenFirstClassNodes = nodes.Count(node => OpenFirstClass(node, minimum)),
            Nodes = nodes.Select(node => new
            {
                node.Id, node.Name, node.Role, node.Accepting, node.ObservedAt, node.ClientsLast10Minutes, node.ModelsLast10Minutes,
                node.HistoryTruncated, node.Vram, node.HasSpareVram, node.ServingSlots, node.AvailableSlots,
                FirstClass = FirstClass(node, minimum), Open = OpenFirstClass(node, minimum),
                RecentModels = FirstClass(node, minimum) ? node.RecentModels : []
            }).ToArray(), Missing = missing
        };
    }

    private async Task<(T[] Values, object[] Missing)> QueryStatisticsAsync<T>(string route,
        Func<CancellationToken, Task<T>> local, CancellationToken cancellation) where T : class
    {
        if (!statisticsQueries.Wait(0))
            throw new PeerFailure(429, "Too many Mango network statistics queries are running.");
        try
        {
            var snapshot = Snapshot;
            var peers = snapshot.Others.ToArray();
            var replies = new T?[peers.Length];
            var observedHere = local(cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, peers.Length), new ParallelOptions
                {
                    MaxDegreeOfParallelism = 32, CancellationToken = deadline.Token
                }, async (index, token) => replies[index] = (await SendAsync<T>(snapshot, peers[index], route, null, token,
                    timeout: TimeSpan.FromMilliseconds(700), recordContact: false))?.Body);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            for (var index = 0; index < peers.Length; index++)
                if (replies[index] is NodeActivity node && node.Id != peers[index].Id)
                    replies[index] = null;
            var values = new[] { await observedHere }.Concat(replies.OfType<T>()).ToArray();
            var missing = peers.Where((_, index) => replies[index] is null)
                .Select(peer => (object)new { peer.Id, peer.Name }).ToArray();
            return (values, missing);
        }
        finally { statisticsQueries.Release(); }
    }
}
