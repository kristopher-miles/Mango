using Mango.Host;
using Mango.Logging;
using Mango.Providers;
using Mango.Resources;
using Mango.Scheduling;

namespace Mango.Peers;

internal sealed partial class PeerNetwork
{
    private const int MaxIngress = 512;
    private const int MaxDestinations = 12;
    private const int WarmResponseSeconds = 30;
    private const int ColdResponseSeconds = 60;
    private const long MaxIngressBytes = 384L * 1024 * 1024;
    private readonly ServingQueue serving = new(providers, time);
    private readonly string schedulingEpoch = Guid.NewGuid().ToString("N");
    private readonly RouteMemory affinity = new(time);
    private readonly object routing = new();
    private readonly Dictionary<Guid, IngressRequest> ingress = [];
    private readonly Dictionary<Guid, (Guid Node, Guid Suggested)> advice = [];
    private readonly Dictionary<(Guid, string), HostUse> hostUse = [];
    private readonly Dictionary<Guid, DateTimeOffset> routeProbeAfter = [];
    private readonly Queue<RecentService> recentServices = new();
    private readonly Queue<IngressActivity> recentIngress = new();
    private ITimer? recentRoutingExpiry;
    private int schedulingGeneration;
    private readonly object discoveryLock = new();
    private Task? discovery;
    private DateTimeOffset discoverAfter;
    private long ingressBytes;
    private int discoveryRuns;
    private int submissions;
    private int stopQueries;
    private int placementChecks;
    private int digestMerges;

    private sealed class HostUse
    {
        public int Active { get; set; }
        public double? RuntimeMs { get; set; }
        public DateTimeOffset AvoidUntil { get; set; }
        public DateTimeOffset LastUsed { get; set; }
        public int Failures { get; set; }
    }

    private sealed record RecentService(Guid Origin, AttemptTicket Ticket, InferenceShape Shape, DateTimeOffset At);
    private sealed record IngressActivity(Guid Id, string Alias, InferenceOperation Operation, InferenceSource Source,
        string? KeyName, KeyPriority Priority, DateTimeOffset Arrived, DateTimeOffset Finished, AttemptTrace[] Attempts,
        bool Output, string? Reason, RequestUsage Usage, bool Cancelled);

    public int QueueWaitSeconds => Snapshot.Records.Queue?.WaitSeconds ?? QueuePolicy.DefaultWaitSeconds;

    private void ClearSchedulingMemory()
    {
        serving.ClearActivity();
        lock (routing)
        {
            schedulingGeneration++;
            affinity.Clear();
            routeProbeAfter.Clear();
            advice.Clear();
            recentServices.Clear();
            networkServices.Clear();
            networkHistoryDroppedAt = null;
            activityCounters = new(Guid.NewGuid());
            recentIngress.Clear();
            ArmRoutingExpiry();
            foreach (var key in hostUse.Where(item => item.Value.Active == 0).Select(item => item.Key).ToArray())
                hostUse.Remove(key);
        }
        SignalRequests();
    }

    private void ArmRoutingExpiry()
    {
        if (recentRoutingExpiry is null)
            return;
        var lastIngress = recentIngress.TryPeek(out var ingressItem) ? ingressItem.Finished : DateTimeOffset.MaxValue;
        var lastService = recentServices.TryPeek(out var serviceItem) ? serviceItem.At : DateTimeOffset.MaxValue;
        var first = lastIngress < lastService ? lastIngress : lastService;
        var delay = first == DateTimeOffset.MaxValue ? Timeout.InfiniteTimeSpan : first.AddMinutes(5) - clock.GetUtcNow();
        recentRoutingExpiry.Change(delay >= TimeSpan.Zero || delay == Timeout.InfiniteTimeSpan ? delay : TimeSpan.Zero,
            Timeout.InfiniteTimeSpan);
    }

    private void ExpireRoutingMemory()
    {
        bool changed;
        lock (routing)
        {
            var cutoff = clock.GetUtcNow().AddMinutes(-5);
            changed = recentIngress.TryPeek(out var item) && item.Finished <= cutoff;
            while (recentIngress.TryPeek(out var ingressItem) && ingressItem.Finished <= cutoff)
                recentIngress.Dequeue();
            while (recentServices.TryPeek(out var serviceItem) && serviceItem.At <= cutoff)
                recentServices.Dequeue();
            ArmRoutingExpiry();
        }
        if (changed)
            SignalRequests();
    }

    public async Task SetQueuePolicyAsync(HttpRequest request, int seconds, CancellationToken cancellation, int? expectedWaitSeconds = null)
    {
        if (seconds is <= 0 or > QueuePolicy.MaxWaitSeconds)
            throw new PeerFailure(400, $"Enter a queue wait from 1 to {QueuePolicy.MaxWaitSeconds} seconds.");
        var (before, after) = await ChangeAsync(current =>
        {
            var self = RequireMember(current);
            RequireAdmin(current, AdminHeader(request));
            if (expectedWaitSeconds is { } expected && expected != (current.Records.Queue?.WaitSeconds ?? QueuePolicy.DefaultWaitSeconds))
                throw new PeerFailure(409, "The queue wait changed elsewhere. Review its current value.", "conflict");
            return current.Records.Queue?.WaitSeconds == seconds ? current.Disk : current.Disk with
            {
                Records = current.Records with { Queue = new(Next(current, self.Id), seconds) }
            };
        }, cancellation);
        await PushChangesAsync(before, after, cancellation);
    }

    public object SchedulingView()
    {
        var counts = serving.Counts;
        var servingActivity = serving.Activity();
        var cutoff = clock.GetUtcNow().AddMinutes(-5);
        lock (routing)
            return new
            {
                QueueWaitSeconds, counts.Waiting, counts.Running, DiscoveryRuns = Volatile.Read(ref discoveryRuns),
                Submissions = Volatile.Read(ref submissions), StopQueries = Volatile.Read(ref stopQueries),
                PlacementChecks = Volatile.Read(ref placementChecks), DigestMerges = Volatile.Read(ref digestMerges),
                ObservedAt = clock.GetUtcNow(), Serving = servingActivity, LocalResources = providers.Resources?.Status,
                Ingress = ingress.Values.Select(item => new { item.Id, item.Alias, item.Operation, item.Source,
                    item.Access.KeyId, item.Access.KeyName, item.Access.Priority, item.Arrived, item.QueueUntil, item.OutputStarted,
                    item.Usage, Attempts = item.Attempts.ToArray() }).ToArray(),
                Recent = recentIngress.Where(item => item.Finished >= cutoff).TakeLast(48).ToArray()
            };
    }

    public object ModelList(InferenceAccess? access)
    {
        var inventory = Inventory().Where(item => ReachableForRouting(item.Node) && item.Model.LocallyAvailable == true &&
            item.Model.Operations.Any(operation => access?.Allows(operation) != false)).ToArray();
        var names = inventory.SelectMany(item => RoutingNames(item.Model)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return new { @object = "list", data = names.Select(alias => DescribeModel(alias,
            inventory.Where(item => MatchesRouteName(item.Model, alias)).Select(item => item.Model).ToArray(), access)).ToArray() };
    }

    internal static object DescribeModel(string alias, ObservedDeployment[] models, InferenceAccess? access = null)
    {
        var row = new Dictionary<string, object?>
        {
        ["id"] = alias, ["object"] = "model", ["owned_by"] = "mango",
        ["input_modalities"] = models.SelectMany(model => model.Inputs).Distinct().Order().ToArray(),
        ["output_modalities"] = models.SelectMany(model => model.Outputs).Distinct().Order().ToArray(),
        ["capabilities"] = models.SelectMany(model => model.Operations).Where(operation => access?.Allows(operation) != false)
            .Select(operation => operation.ToString().ToLowerInvariant())
            .Concat(models.Any(model => model.Inputs.Contains("image")) ? new[] { "vision" } : [])
            .Concat(models.Any(model => model.ClientTools) ? new[] { "tools" } : []).Distinct().Order().ToArray()
        };
        var chat = models.Where(model => model.Operations.Contains(InferenceOperation.Chat)).ToArray();
        if (chat.Length > 0 && access?.Allows(InferenceOperation.Chat) != false)
            row["reasoning_efforts"] = (chat[0].ReasoningEfforts ?? []).Where(effort =>
                chat.All(model => model.ReasoningEfforts?.Contains(effort) == true)).ToArray();
        // A pooled alias advertises capacity from eligible deployments, independently of benchmarks.
        var pooled = models.Count(model => string.Equals(model.EffectiveAlias, alias, StringComparison.OrdinalIgnoreCase)) > 1;
        var context = pooled ? models.Select(model => model.Context).DefaultIfEmpty().Max()
            : models.Any(model => model.Context is null) ? null : models.Select(model => model.Context).DefaultIfEmpty().Min();
        row["context_size_by_input"] = models.SelectMany(model => model.Inputs).Distinct()
            .Select(input => (Input: input, Context: models.Where(model => model.Inputs.Contains(input))
                .Select(model => model.Context).DefaultIfEmpty().Max()))
            .Where(item => item.Context is not null).ToDictionary(item => item.Input, item => item.Context);
        if (context is not null) row["context_size"] = context;
        return row;
    }

    public async Task RouteAsync(InferenceOperation operation, HttpContext context, CancellationToken cancellation)
    {
        var arrived = clock.GetUtcNow();
        var age = clock.GetTimestamp();
        var log = LogCapture.Of(context);
        var routingLog = log is null ? null : new RoutingLog();
        var logGeneration = log is null ? Logs.Configuration.Epoch.Generation : log.Generation;
        var limit = TimeSpan.FromSeconds(QueueWaitSeconds);
        if (providers.Resources is { } resources)
            await resources.ClientArrivedAsync(cancellation);
        using var payload = await providers.ReadInferenceAsync(operation, context, cancellation);
        log?.AcceptedInput();
        if (log?.Entry is { } captured)
            log.Entry = captured with { Alias = payload.Alias };
        if (string.Equals(payload.Alias, "best", StringComparison.OrdinalIgnoreCase) &&
            !Inventory().Any(item => HasProviderIdentifier(item.Model, payload.Alias)))
            throw new ProviderFailure(501, "Automatic best-model selection is not available.");
        var access = InferenceAccess.Of(context) ?? throw new ProviderFailure(401, "The inference credential is required.");
        var source = InferenceSource.Of(context);
        var session = payload.SessionHash;
        var identity = access.KeyId ?? Guid.Empty;
        var item = new IngressRequest(log?.Id ?? Guid.NewGuid(), arrived, arrived + limit, access, source, payload.Alias, operation, payload);
        payload.TrackUsage(() => clock.GetElapsedTime(age).TotalMilliseconds, SignalRequests);
        int generation;
        lock (routing)
        {
            if (ingress.Count >= MaxIngress || ingressBytes + payload.Bytes > MaxIngressBytes)
                throw new ProviderFailure(429, "Mango's ingress input limit is busy.");
            ingress.Add(item.Id, item);
            ingressBytes += payload.Bytes;
            generation = schedulingGeneration;
        }
        SignalRequests();
        Action? stopResponseTimer = null;
        context.Response.OnStarting(() =>
        {
            Interlocked.Exchange(ref stopResponseTimer, null)?.Invoke();
            lock (routing)
            {
                item.OutputStarted = true;
                if (ingress.ContainsKey(item.Id) && item.Attempts.Count > 0)
                {
                    var index = item.Attempts.Count - 1;
                    item.Attempts[index] = item.Attempts[index] with { State = AttemptState.Running };
                }
            }
            SignalRequests();
            return Task.CompletedTask;
        });
        var routeTime = limit - clock.GetElapsedTime(age);
        using var routeTimeout = new CancellationTokenSource(routeTime > TimeSpan.Zero ? routeTime : TimeSpan.Zero, clock);
        using var routeBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, routeTimeout.Token);
        try
        {
            var prefixes = session is null ? payload.Prefixes() : [];
            var tried = new HashSet<(Guid Node, string Deployment)>();
            var unreachable = new Dictionary<Guid, (Uri[] Origins, string Epoch)>();
            List<ContextRejection>? contextRejections = null;
            (Guid Node, string Deployment)? deferred = null;
            var attemptCount = 0;
            var choices = await ObserveRouteChoicesAsync(payload.Shape, access.KeyId, routeBudget.Token, routingLog);
            var hint = affinity.Find(identity, payload.Shape, session, prefixes, clock.GetUtcNow());
            var searched = false;
            AttemptReply? last = null;
            Guid? suggested = null;
            while (attemptCount < MaxDestinations && limit > clock.GetElapsedTime(age))
            {
                cancellation.ThrowIfCancellationRequested();
                var attempt = Guid.NewGuid();
                var choice = Choose(choices, tried, unreachable, hint, suggested, item, attempt,
                    routingLog, out var warm, out var tryOtherHost);
                if (choice is null)
                {
                    if (!searched && last is not { Status: < 500 and not 409 and not 422 } && Ready && IsMember)
                    {
                        searched = true;
                        routingLog?.Add("Discovery", "No untried candidate could be selected. Refreshing known placements.");
                        await DiscoverMissingAsync(routeBudget.Token);
                        choices = await ObserveRouteChoicesAsync(payload.Shape, access.KeyId, routeBudget.Token, routingLog);
                        foreach (var candidate in choices)
                            if (unreachable.TryGetValue(candidate.Node, out var failed) &&
                                (failed.Epoch != candidate.ServingEpoch || !failed.Origins.SequenceEqual(InferenceOrigins(candidate.Node))))
                            {
                                unreachable.Remove(candidate.Node);
                                tried.RemoveWhere(item => item.Node == candidate.Node);
                            }
                        continue;
                    }
                    if (deferred is not { } waiting || !tried.Remove(waiting))
                        break;
                    deferred = null;
                    routingLog?.Add("Reconsidered", "The other known placements have been exhausted.",
                        waiting.Node, RouteNodeName(waiting.Node), waiting.Deployment);
                    choices = await ObserveRouteChoicesAsync(payload.Shape, access.KeyId, routeBudget.Token, routingLog);
                    continue;
                }
                var destination = (choice.Node, choice.Deployment);
                tried.Add(destination);
                if (attemptCount > 0) payload.ResetAttemptUsage();
                SignalRequests();
                attemptCount++;
                var elapsed = clock.GetElapsedTime(age);
                var remaining = limit - elapsed;
                var here = Snapshot.Self?.Id ?? Guid.Empty;
                var origins = InferenceOrigins(choice.Node).ToArray();
                routingLog?.Add("Submitted", tryOtherHost ? "Another host is eligible to start without waiting or swapping."
                    : "No other host was confirmed ready to start immediately.", choice.Node, RouteNodeName(choice.Node), choice.Deployment);
                var ticket = new AttemptTicket(item.Id, attempt, access.KeyId, choice.Deployment,
                    clock.GetUtcNow() - elapsed, clock.GetUtcNow() + remaining, session, choice.ServingEpoch, source, logGeneration, tryOtherHost,
                    warm && tryOtherHost ? clock.GetUtcNow().AddMilliseconds(Math.Min(WarmWaitMilliseconds, remaining.TotalMilliseconds / 2)) : null,
                    contextRejections?.ToArray());
                var started = clock.GetTimestamp();
                var result = new AttemptReply(AttemptState.Uncertain, 503, "The attempt ended without a confirmed result.");
                // Recovery may use an eligible cold alternate that needs a swap. Keep
                // TryOtherHost's immediate-start semantics separate from this watchdog.
                var recoverableAlternate = choices.Any(other => other.Node != choice.Node &&
                    !other.ContextTooSmall && !tried.Contains((other.Node, other.Deployment)) &&
                    !unreachable.ContainsKey(other.Node));
                using var noResponse = recoverableAlternate && remaining > TimeSpan.FromSeconds(2) ? new CancellationTokenSource() : null;
                using var attemptWait = noResponse is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellation, noResponse.Token);
                var attemptCancellation = attemptWait?.Token ?? cancellation;
                if (noResponse is not null)
                {
                    var responded = 0;
                    var timer = clock.CreateTimer(_ =>
                    {
                        if (Interlocked.Exchange(ref responded, 1) == 0)
                            _ = YieldWaitingAttemptAsync(choice.Node, ticket, noResponse);
                    }, null,
                        TimeSpan.FromSeconds(Math.Min(choice.Loaded ? WarmResponseSeconds : ColdResponseSeconds, remaining.TotalSeconds / 3)),
                        Timeout.InfiniteTimeSpan);
                    stopResponseTimer = () =>
                    {
                        Interlocked.Exchange(ref responded, 1);
                        timer.Dispose();
                    };
                }
                try
                {
                    if (choice.Node == here)
                        result = await SubmitLocalAsync(here, ticket, payload, access, context, attemptCancellation);
                    else if (contacts.GetValueOrDefault(choice.Node) is not { Reachable: true, LastChecked: { } checkedAt } ||
                        checkedAt < clock.GetUtcNow().AddSeconds(-10))
                    {
                        var state = await ProbeRemotePlacementAsync(Snapshot, choice, payload.Shape, access.KeyId, routeBudget.Token);
                        if (routingLog is not null)
                            LogPlacementProbe(routingLog, choice.Node, choice.Deployment, state);
                        result = state?.Eligible == true
                            ? await SubmitPeerAsync(choice.Node, ticket, clock.GetElapsedTime(age), limit - clock.GetElapsedTime(age),
                                payload, context, attemptCancellation)
                            : new(AttemptState.Rejected, 503, state?.Reason ?? "The selected peer could not confirm an eligible placement.",
                                Unreachable: !ReachableForRouting(choice.Node));
                    }
                    else
                        result = await SubmitPeerAsync(choice.Node, ticket, elapsed, remaining, payload, context, attemptCancellation);
                    if (noResponse?.IsCancellationRequested == true && !cancellation.IsCancellationRequested &&
                        !context.Response.HasStarted && !result.LoadFailed && result.Retryable)
                        result = result with { Reason = "The serving attempt stopped after making no response progress in time.", Deferred = true };
                }
                catch (OperationCanceledException) when (noResponse?.IsCancellationRequested == true && !cancellation.IsCancellationRequested &&
                    choice.Node != here && !context.Response.HasStarted)
                {
                    result = new(AttemptState.Rejected, 504, "The selected peer did not respond before submission in time.", Deferred: true);
                }
                finally
                {
                    Interlocked.Exchange(ref stopResponseTimer, null)?.Invoke();
                    routingLog?.Add("Attempt result", $"HTTP {result.Status}, {result.State}. {result.Reason}".TrimEnd(),
                        choice.Node, RouteNodeName(choice.Node), choice.Deployment);
                    lock (routing)
                    {
                        item.OutputStarted |= context.Response.HasStarted;
                        var index = item.Attempts.Count - 1;
                        item.Attempts[index] = item.Attempts[index] with { State = result.State, Status = result.Status, Timing = result.Timing,
                            Reason = result.Reason, QueueMilliseconds = result.QueueMilliseconds, LoadMilliseconds = result.LoadMilliseconds };
                        var use = hostUse[(choice.Node, choice.Deployment)];
                        use.Active--;
                        if (result.State == AttemptState.Completed)
                        {
                            use.Failures = 0;
                            use.AvoidUntil = default;
                            var measured = result.Timing?.Elapsed.TotalMilliseconds ?? clock.GetElapsedTime(started).TotalMilliseconds;
                            use.RuntimeMs = use.RuntimeMs is { } prior ? (prior * 3 + measured) / 4 : measured;
                        }
                        // A context or feature refusal is specific to this request.
                        if (result.Retryable && result.Status != 422)
                        {
                            use.Failures = Math.Min(5, use.Failures + 1);
                            use.AvoidUntil = clock.GetUtcNow().AddMilliseconds((result.LoadFailed ? 5000 : 125) << use.Failures);
                        }
                    }
                    SignalRequests();
                }
                if (result.State == AttemptState.Completed)
                {
                    if (routingLog is not null) routingLog.End = "The selected deployment completed the request.";
                    lock (routing)
                        if (generation == schedulingGeneration)
                            affinity.Remember(new(item.Id, identity, payload.Alias, operation, session, prefixes.LastOrDefault(),
                                choice with { Epoch = result.Epoch }, clock.GetUtcNow().AddMinutes(5),
                                advice.TryGetValue(item.Id, out var route) && route.Node == choice.Node ? route.Suggested : null));
                    return;
                }
                cancellation.ThrowIfCancellationRequested();
                if (item.OutputStarted)
                {
                    if (routingLog is not null) routingLog.End = "Rerouting stopped because output had already started.";
                    context.Abort();
                    return;
                }
                last = result;
                if (result is { State: AttemptState.Failed, Status: 422, Reason: ProviderAdapter.ContextLimitExceeded, Epoch: { } epoch } &&
                    new ContextRejection(choice.Node, choice.Deployment, epoch) is { Valid: true } rejection)
                    (contextRejections ??= []).Add(rejection);
                if (result.Deferred && recoverableAlternate) deferred ??= destination;
                if (result.Unreachable)
                    unreachable[choice.Node] = (origins, choice.ServingEpoch);
                if (!result.Retryable)
                {
                    if (routingLog is not null)
                        routingLog.End = result.State == AttemptState.Uncertain
                            ? "Rerouting stopped because Mango could not confirm the previous execution owner had stopped."
                            : "The serving response was final and did not permit a retry.";
                    break;
                }
                routingLog?.Add("Retry", "The serving attempt ended safely before output. Checking other viable deployments.");
                suggested = result.SuggestedNode;
                if (limit > clock.GetElapsedTime(age))
                    choices = await ObserveRouteChoicesAsync(payload.Shape, access.KeyId, routeBudget.Token, routingLog);
            }
            if (routingLog is not null)
                routingLog.End ??= clock.GetElapsedTime(age) >= limit ? "The original request deadline expired before another attempt could start."
                    : attemptCount >= MaxDestinations ? "The request reached Mango's attempt limit."
                    : "No eligible untried deployment remained.";
            if (last is { Retryable: false })
                throw new ProviderFailure(last.Status, last.Reason ?? "The inference attempt failed.");
            if (clock.GetElapsedTime(age) >= limit)
                throw new ProviderFailure(504, "The request expired while waiting for inference.");
            if (last is not null)
                throw new ProviderFailure(last.Status, last.Reason ?? "The inference attempt failed.");
            if (Candidates(payload.Shape).Length == 0 && Inventory().Any(host => ReachableForRouting(host.Node) &&
                    host.Model.LocallyAvailable == true && MatchesRouteName(host.Model, payload.Alias)))
                throw new ProviderFailure(422, "The available deployments do not support this operation, context, or request features.");
            throw new ProviderFailure(503, "No eligible model host has available inference capacity.");
        }
        catch (ProviderFailure error)
        {
            item.Reason = error.Message;
            throw;
        }
        catch (OperationCanceledException) when (routeTimeout.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            item.Reason = "The request expired while waiting for inference.";
            if (routingLog is not null) routingLog.End = "The original request deadline expired before another attempt could start.";
            throw new ProviderFailure(504, item.Reason);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            item.Reason = context.RequestAborted.IsCancellationRequested ? "The client disconnected." : "Inference authority or host service ended.";
            if (routingLog is not null) routingLog.End = item.Reason;
            throw;
        }
        finally
        {
            RecordRoute(log, item, payload, routingLog);
            lock (routing)
            {
                ingress.Remove(item.Id);
                advice.Remove(item.Id);
                ingressBytes -= payload.Bytes;
                if (generation == schedulingGeneration)
                {
                    if (recentIngress.Count == 64)
                        recentIngress.Dequeue();
                    recentIngress.Enqueue(new(item.Id, item.Alias, item.Operation, item.Source, item.Access.KeyName, item.Access.Priority,
                        item.Arrived, clock.GetUtcNow(), item.Attempts.ToArray(), item.OutputStarted, item.Reason,
                        payload.Usage, cancellation.IsCancellationRequested && item.Attempts.LastOrDefault()?.State != AttemptState.Completed));
                    ArmRoutingExpiry();
                }
            }
            SignalRequests();
        }
    }

    private static void CancelResponseWait(CancellationTokenSource deadline)
    {
        try { _ = deadline.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    private PlacementChoice? Choose(PlacementChoice[] choices, HashSet<(Guid, string)> tried,
        Dictionary<Guid, (Uri[] Origins, string Epoch)> unreachable, RouteAffinity? hint, Guid? suggested, IngressRequest request,
        Guid attempt, RoutingLog? routingLog, out bool warm, out bool tryOtherHost)
    {
        warm = false;
        tryOtherHost = false;
        var now = clock.GetUtcNow();
        var selected = providers.View.Selected;
        var here = Snapshot.Self?.Id ?? Guid.Empty;
        lock (routing)
        {
            if (routingLog is not null)
                foreach (var item in choices)
                {
                    var reason = tried.Contains((item.Node, item.Deployment)) ? "This deployment already had an attempt for this request."
                        : unreachable.ContainsKey(item.Node) || !ReachableForRouting(item.Node) ? "The host was not reachable." : null;
                    if (reason is not null)
                        routingLog.Add("Skipped", reason, item.Node, RouteNodeName(item.Node), item.Deployment);
                }
            var available = choices.Where(item => ReachableForRouting(item.Node) && !unreachable.ContainsKey(item.Node) &&
                !tried.Contains((item.Node, item.Deployment))).Select(item =>
            {
                var use = hostUse.GetValueOrDefault((item.Node, item.Deployment));
                var inFlight = use?.Active ?? 0;
                // Probes can race each other. Count placements already claimed by this
                // ingress under the same lock as the next claim, without double counting
                // a busy probe that may already include one of those requests.
                var depth = Math.Max(item.Busy ? 1 : 0, inFlight / Math.Max(1, item.Slots));
                var wait = depth * Math.Max(1, use?.RuntimeMs ?? 1000);
                if (use?.AvoidUntil > now)
                    wait += (use.AvoidUntil - now).TotalMilliseconds;
                return (Placement: item, Depth: depth, RecentFailure: use?.AvoidUntil > now, Wait: wait, NodeBusy: item.NodeBusy ||
                    hostUse.Any(entry => entry.Key.Item1 == item.Node && entry.Value.Active > 0),
                    Cost: wait + (item.Loaded ? 0 : 1000) + (item.PromptMilliseconds ?? 0));
            }).OrderBy(item => item.Placement.ContextTooSmall).ThenBy(item => item.Placement.Displaces || item.Depth > 0)
                .ThenBy(item => item.Placement.Displaces).ThenBy(item => item.Depth > 0)
                .ThenBy(item => item.RecentFailure)
                .ThenByDescending(item => item.Placement.VerifiedFit)
                .ThenBy(item => item.Depth)
                .ThenBy(item => item.Depth > 0 ? item.Wait : 0)
                .ThenBy(item => item.Depth == 0 && item.NodeBusy)
                .ThenByDescending(item => item.Placement.Exact)
                .ThenByDescending(item => item.Placement.VerifiedFit ? null : item.Placement.Context)
                .ThenByDescending(item => item.Depth == 0 ? item.Placement.GenerationTokensPerSecond : null)
                .ThenBy(item => item.Cost)
                .ThenByDescending(item => item.Placement.Deployment == selected).ThenByDescending(item => item.Placement.Node == here)
                .ThenBy(item => HashCode.Combine(here, item.Placement.Node))
                .ThenBy(item => item.Placement.Deployment, StringComparer.Ordinal).ToArray();
            if (routingLog is not null)
                for (var index = 0; index < available.Length; index++)
                {
                    var item = available[index];
                    var placement = item.Placement;
                    var speed = placement.GenerationTokensPerSecond is { } rate
                        ? FormattableString.Invariant($", {rate:F1} tok/s") : "";
                    var reason = FormattableString.Invariant(
                        $"Rank {index + 1}: {(placement.Exact ? "native name" : "alias")}, {(placement.Loaded ? "loaded" : "cold")}, {placement.Slots} slot(s), depth {item.Depth}, wait {item.Wait:F0} ms, score {item.Cost:F0}, {(item.NodeBusy ? "host active" : "host idle")}, {(placement.Displaces ? "swap" : "no swap")}, {(placement.ContextTooSmall ? "context too small" : placement.VerifiedFit ? "estimated fit" : "fit unverified")}{speed}{(item.RecentFailure ? ", recent failure" : "")}.");
                    routingLog.Add("Ranked", reason, placement.Node, RouteNodeName(placement.Node), placement.Deployment);
                }
            if (available.Length == 0)
                return null;
            var best = available[0];
            // Concurrent branches can share the same completed transcript. Only one
            // inherits its cache preference unless the client identifies the session.
            if (hint is { Session: null } && ingress.Values.Any(other => other != request && other.InferredParent == hint.Request))
            {
                routingLog?.Add("Affinity", "Another request is continuing this history. Routing this branch independently.");
                hint = null;
            }
            request.InferredParent = hint is { Session: null } ? hint.Request : null;
            // The serving queue bounds the actual warm wait. A previous turn's
            // duration or a different request's failure does not invalidate a
            // live, eligible instance. A failed attempt here is excluded by tried.
            if (hint is { Advice: null, Placement.Epoch: { } epoch } && available.FirstOrDefault(item => item.Placement.Node == hint.Placement.Node &&
                item.Placement.Deployment == hint.Placement.Deployment && item.Placement.Loaded && item.Placement.Epoch == epoch &&
                item.Placement.ServingEpoch == hint.Placement.ServingEpoch) is { Placement: not null } cached &&
                !cached.Placement.ContextTooSmall && !cached.Placement.Displaces &&
                ComparableRoute(cached.Placement, best.Placement))
            {
                best = cached;
                warm = true;
            }
            else if (suggested is { } advised && available.FirstOrDefault(item => item.Placement.Node == advised) is { Placement: not null } recommended &&
                ComparableRoute(recommended.Placement, best.Placement) && recommended.Wait < best.Wait)
                best = recommended;
            var choice = best.Placement;
            tryOtherHost = available.Any(other => other.Placement.Node != choice.Node && other.Depth == 0 &&
                !other.Placement.ContextTooSmall && !other.Placement.Displaces);
            routingLog?.Add("Selected", warm ? hint!.Session is null
                ? "Preferred the still-loaded worker for the matching conversation history."
                : "Preferred the still-loaded worker for this explicit session."
                : best.Placement != available[0].Placement ? "Preferred the serving node's recommendation because it had a shorter wait."
                : "Chose the highest-ranked viable placement.", choice.Node, RouteNodeName(choice.Node), choice.Deployment);
            if (hostUse.Count >= 4096)
                foreach (var old in hostUse.Where(entry => entry.Value.Active == 0).OrderBy(entry => entry.Value.LastUsed).Take(256).ToArray())
                    hostUse.Remove(old.Key);
            var key = (choice.Node, choice.Deployment);
            if (!hostUse.TryGetValue(key, out var state))
                hostUse.Add(key, state = new());
            state.Active++;
            state.LastUsed = now;
            request.Attempts.Add(new(attempt, choice.Node, choice.Deployment, now, AttemptState.Waiting, 0));
            return choice;
        }
    }

    private static bool ComparableRoute(PlacementChoice candidate, PlacementChoice best) =>
        candidate.ContextTooSmall == best.ContextTooSmall && candidate.Displaces == best.Displaces &&
        (candidate.VerifiedFit || !best.VerifiedFit);

    private string? RouteNodeName(Guid node) =>
        Snapshot.Nodes.GetValueOrDefault(node)?.Name ?? (node == (Snapshot.Self?.Id ?? Guid.Empty) ? "This computer" : null);

    private async Task<PlacementChoice[]> ObserveRouteChoicesAsync(InferenceShape shape, Guid? key,
        CancellationToken cancellation, RoutingLog? routingLog = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (routingLog is not null) routingLog.Round++;
        var choices = Candidates(shape, routingLog);
        var recovery = ProbeOfflineRoutesAsync(shape, choices.Length == 0 ? cancellation : stopping.Token);
        if (choices.Length == 0)
        {
            await recovery;
            choices = Candidates(shape, routingLog);
        }
        if (choices.Select(choice => choice.Node).Distinct().Take(2).Count() < 2)
            return choices;

        var current = Snapshot;
        var here = current.Self?.Id ?? Guid.Empty;
        var probes = choices.OrderBy(choice => choice.ContextTooSmall).ThenByDescending(choice => choice.VerifiedFit)
            .ThenByDescending(choice => choice.Exact)
            .ThenByDescending(choice => choice.GenerationTokensPerSecond).GroupBy(choice => choice.Node)
            .Select(group => group.First()).Take(4);
        var states = await Task.WhenAll(probes.Select(async choice =>
        {
            if (choice.Node == here)
                return (choice.Node, choice.Deployment, State: await LocalPlacementStateAsync(shape, choice.Deployment, cancellation));
            return (choice.Node, choice.Deployment, State: await ProbeRemotePlacementAsync(current, choice, shape, key, cancellation));
        }));
        var live = states.ToDictionary(state => (state.Node, state.Deployment), state => state.State);
        if (routingLog is not null)
            foreach (var (node, deployment, state) in states)
                LogPlacementProbe(routingLog, node, deployment, state);
        return choices.Where(choice => ReachableForRouting(choice.Node) &&
                (!live.TryGetValue((choice.Node, choice.Deployment), out var state) || state?.Eligible == true))
            .Select(choice => live.GetValueOrDefault((choice.Node, choice.Deployment)) is { Eligible: true } state
            ? choice with { Busy = state.Busy ?? choice.Busy, Displaces = state.Displaces ?? choice.Displaces,
                NodeBusy = state.NodeBusy ?? choice.NodeBusy, ContextTooSmall = state.ContextTooSmall ?? choice.ContextTooSmall,
                Loaded = state.Loaded ?? choice.Loaded, Epoch = state.Loaded.HasValue ? state.PlacementEpoch : choice.Epoch } : choice).ToArray();
    }

    private void LogPlacementProbe(RoutingLog log, Guid node, string deployment, PlacementCheckReply? state)
    {
        var reason = state switch
        {
            null => "The placement probe did not receive a response.",
            { Eligible: false } => state.Reason ?? "The peer rejected this placement without a reason.",
            { Busy: true } => state.Reason ?? "The peer reported conflicting work or an occupied provider slot.",
            { Displaces: true } => state.Reason ?? "The peer reported that a model swap is required.",
            { ContextTooSmall: true } => "The peer reported insufficient context for the requested output.",
            _ => "The peer confirmed the placement can accept the request."
        };
        log.Add("Placement probe", reason, node, RouteNodeName(node), deployment);
    }

    private async Task<PlacementCheckReply?> ProbeRemotePlacementAsync(PeerSnapshot current, PlacementChoice choice, InferenceShape shape,
        Guid? key, CancellationToken cancellation)
    {
        if (!current.Nodes.TryGetValue(choice.Node, out var peer) || peer.Removed || !ReachableForRouting(choice.Node))
            return null;
        Interlocked.Increment(ref placementChecks);
        var reply = await SendAsync<PlacementCheckReply>(current, peer, "inference/eligible",
            new PlacementCheck(key, choice.Deployment, shape, Routing: true), cancellation, refresh: true, timeout: TimeSpan.FromMilliseconds(350));
        return reply?.Body;
    }

    private async Task ProbeOfflineRoutesAsync(InferenceShape shape, CancellationToken cancellation)
    {
        if (!contacts.Values.Any(contact => !contact.Reachable))
            return;
        var current = Snapshot;
        var peers = Inventory().Where(item => MatchesRouteName(item.Model, shape.Alias) && !ReachableForRouting(item.Node))
            .Select(item => item.Node).Distinct().ToArray();
        var now = clock.GetUtcNow();
        Guid[] due;
        lock (routing)
        {
            due = peers.Where(node => routeProbeAfter.GetValueOrDefault(node) <= now &&
                contacts.GetValueOrDefault(node)?.LastChecked <= now.AddSeconds(-10))
                .OrderBy(node => routeProbeAfter.GetValueOrDefault(node)).Take(4).ToArray();
            foreach (var node in due)
                routeProbeAfter[node] = now.AddSeconds(10);
        }
        try
        {
            await Task.WhenAll(due.Select(async node =>
            {
                if (current.Nodes.TryGetValue(node, out var peer) && !peer.Removed)
                    await SendAsync<object>(current, peer, "ping", null, cancellation, refresh: true,
                        timeout: TimeSpan.FromMilliseconds(750));
            }));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private bool ReachableForRouting(Guid node) => contacts.GetValueOrDefault(node)?.Reachable != false;

    private async Task<AttemptReply> SubmitLocalAsync(Guid origin, AttemptTicket ticket, InferenceRequest payload,
        InferenceAccess access, HttpContext context, CancellationToken cancellation)
    {
        var generation = Volatile.Read(ref schedulingGeneration);
        var log = Logs.Configuration;
        var received = clock.GetUtcNow();
        var started = clock.GetTimestamp();
        payload.TrackUsage(() => (received - ticket.Arrived + clock.GetElapsedTime(started)).TotalMilliseconds, SignalRequests);
        var result = await serving.SubmitAsync(new(origin, ticket, payload, access, context, FindAlternateAsync, Advise, DisplaceAsync,
            () => Snapshot.Digest, Suggest), cancellation);
        RecordServing(log, origin, ticket, payload, access, result, received, started);
        if (result.State == AttemptState.Completed)
            lock (routing)
            {
                if (generation == schedulingGeneration)
                {
                    RecordNetworkService(origin, ticket, payload, access, result);
                    if (recentServices.Count == 512)
                        recentServices.Dequeue();
                    recentServices.Enqueue(new(origin, ticket, payload.Shape, clock.GetUtcNow()));
                    ArmRoutingExpiry();
                }
            }
        return result;
    }

    private IEnumerable<(Guid Node, ObservedDeployment Model, string ServingEpoch)> Inventory(bool includeUnavailable = false)
    {
        var view = providers.View;
        var current = Snapshot;
        var here = current.Self?.Id ?? Guid.Empty;
        if (includeUnavailable || !serving.Draining)
            foreach (var deployment in view.Models)
                yield return (here, ObserveDeployment(deployment, view), schedulingEpoch);
        if (!Ready || current.Self is null)
            yield break;
        var sharedModels = current.Records.Models.Where(model => !model.Removed).ToDictionary(model => (model.Owner, model.Deployment));
        foreach (var catalog in current.Records.Catalogs.Where(item => item.Node != here &&
            (includeUnavailable || !Incompatible(item.Node) && item.SchedulingEpoch is not null && item.Role == LocalRole.Contributor) &&
            current.Nodes.TryGetValue(item.Node, out var node) && !node.Removed))
            foreach (var model in catalog.Models)
                if ((includeUnavailable || catalog.ResourceState is null or ContributionState.Contributor) &&
                    sharedModels.TryGetValue((catalog.Node, model.Id), out var shared))
                    yield return (catalog.Node, model.ProviderIdentifiers is not null ? model :
                        model with { EffectiveAlias = model.EffectiveAlias ?? shared.Alias }, catalog.SchedulingEpoch ?? "");
    }

    private static bool HasProviderIdentifier(ObservedDeployment model, string identifier) =>
        ProviderIdentity.PublicIdentifier(identifier) && model.ProviderIdentifiers?.Contains(identifier, StringComparer.Ordinal) == true;

    private static IEnumerable<string> RoutingNames(ObservedDeployment model)
    {
        var identifiers = model.ProviderIdentifiers ?? [];
        foreach (var identifier in identifiers)
            if (ProviderIdentity.PublicIdentifier(identifier) && (identifier == identifiers[0] ||
                identifier == model.EffectiveAlias || !ProviderIdentity.IsInstanceUuid(identifier)))
                yield return identifier;
        if (model.EffectiveAlias is { } alias && ProviderIdentity.PublicIdentifier(alias) && !identifiers.Contains(alias))
            yield return alias;
    }

    private static bool MatchesRouteName(ObservedDeployment model, string identifier) =>
        HasProviderIdentifier(model, identifier) || string.Equals(model.EffectiveAlias, identifier, StringComparison.OrdinalIgnoreCase);

    private ObservedDeployment ObserveDeployment(Deployment model, CatalogView view)
    {
        var endpoint = view.Endpoints.First(item => item.Id == model.EndpointId);
        var protection = providers.Resources;
        var modeSwitch = ProviderCatalog.NeedsModeSwitch(view, model);
        var workloads = model.Model.Operations.Select(operation =>
        {
            if (protection?.IsAvailable(model, endpoint, operation) != true) return null;
            var timing = protection.RouteTiming(model, operation);
            var slots = Math.Clamp(model.Instance?.Slots ?? 1, 1, 128);
            // Older ingresses compare this wire field against the requested workload.
            var limit = new Workload(operation, operation is InferenceOperation.Chat or InferenceOperation.Embeddings or
                InferenceOperation.SystemOne ? model.Context ?? ProviderLimits.MaxContext : ProviderLimits.MaxRequestBytes);
            return new ObservedWorkload(limit, timing.PromptMilliseconds, timing.CacheSavingsMilliseconds, slots,
                GenerationTokensPerSecond: timing.GenerationTokensPerSecond, ProviderGenerationRate: timing.ProviderGenerationRate);
        }).OfType<ObservedWorkload>().ToArray();
        return new(model.Id, DisplayName(model.Model.DisplayName), model.Model.Variant, model.Version, model.Model.Inputs,
            model.Model.Outputs, model.Model.Operations, model.Context, model.ContextSource, model.Online, model.Instance is not null,
            model.Instance?.Fingerprint, model.Instance?.Slots, model.EmbeddingDimensions, model.EmbeddingSpace,
            model.Model.Installed && (protection is null ? model.Eligible : workloads.Length != 0), model.Model.ClientTools,
            model.Model.StructuredOutput, model.MediaTokensPerItem, model.Model.EmbeddingEncodings, model.PlacementEpoch,
            protection is null ? null : workloads, EffectiveAlias: model.Alias, Readiness: protection?.Readiness(model, endpoint,
                exclusiveBlocker: ProviderCatalog.ExclusiveBlocker(view, endpoint), modeSwitch: modeSwitch),
            Origin: model.Model.Origin, SourceDevice: SafeDetail(model.Model.SourceDevice, 100),
            ProviderIdentifiers: model.ProviderIdentifiers, Yolo: model.Yolo, Busy: model.Busy || model.Instance?.Busy == true,
            DiscoveryInputs: model.Instance is null ? model.Model.DiscoveryInputs : null, ReasoningEfforts: model.Model.ReasoningEfforts);
    }

    private PlacementChoice[] Candidates(InferenceShape shape, RoutingLog? routingLog = null)
    {
        var catalog = Inventory().ToArray();
        var matches = catalog.Where(item => MatchesRouteName(item.Model, shape.Alias));
        if (routingLog is not null)
            LogExcludedCatalogs(routingLog, shape.Alias);
        // Reachability cannot change the requested embedding space.
        var canonical = shape.Operation == InferenceOperation.Embeddings
            ? Inventory(includeUnavailable: true).Where(item => MatchesRouteName(item.Model, shape.Alias) &&
                    item.Model.Operations.Contains(InferenceOperation.Embeddings))
                .OrderByDescending(item => HasProviderIdentifier(item.Model, shape.Alias))
                .ThenBy(item => item.Node).ThenBy(item => item.Model.Id, StringComparer.Ordinal).FirstOrDefault().Model
            : null;
        var busyNodes = catalog.Where(item => item.Model.Busy).Select(item => item.Node).ToHashSet();
        var choices = new List<PlacementChoice>();
        foreach (var item in matches)
        {
            var model = item.Model;
            var refusal = !ReachableForRouting(item.Node) ? "The host was not reachable."
                : !model.Operations.Contains(shape.Operation) ? "The deployment does not support this inference operation."
                : model.LocallyAvailable != true ? model.Readiness?.Reason ?? "The peer did not advertise available serving capacity."
                : canonical is not null && (model.EmbeddingDimensions != canonical.EmbeddingDimensions || model.EmbeddingSpace != canonical.EmbeddingSpace)
                    ? "The deployment does not provide the requested embedding space."
                : shape.FitRejection(!model.Loaded && model.DiscoveryInputs is { } discovery
                    ? model.Inputs.Concat(discovery).ToArray() : model.Inputs, model.ClientTools, model.StructuredOutput);
            if (refusal is not null)
            {
                routingLog?.Add("Catalog exclusion", refusal, item.Node, RouteNodeName(item.Node), model.Id);
                continue;
            }
            var timing = model.Workloads?.FirstOrDefault(work => work.Limit.Operation == shape.Operation);
            var contextBound = (long?)model.Context ?? (!model.Loaded && timing is { Qualified: true } ? timing.Limit.Units : (long?)null);
            var busy = model.Busy || model.Readiness?.State == "busy";
            var residentBusy = busy && !model.Loaded && model.Endpoint is { } endpoint &&
                catalog.Any(other => other.Node == item.Node && other.Model.Endpoint == endpoint && other.Model.Loaded);
            choices.Add(new(item.Node, model.Id, model.PlacementEpoch, model.Loaded,
                shape.Items == 1 ? timing?.Slots ?? 1 : 1, timing?.PromptMilliseconds, timing?.GenerationTokensPerSecond,
                item.ServingEpoch, shape.FitsEstimatedContext(contextBound, model.MediaTokensPerItem), contextBound,
                busy, residentBusy, busyNodes.Contains(item.Node),
                shape.OutputExceedsContext(model.ContextSource, model.Context), HasProviderIdentifier(model, shape.Alias)));
        }
        return choices.ToArray();
    }

    private void LogExcludedCatalogs(RoutingLog log, string alias)
    {
        var current = Snapshot;
        var here = current.Self?.Id ?? Guid.Empty;
        if (serving.Draining)
            log.Add("Catalog exclusion", "This node is draining for maintenance.", here, RouteNodeName(here));
        if (!Ready || current.Self is null)
        {
            log.Add("Catalog exclusion", "Peer routing is unavailable while the ingress is unenrolled or reconciling.");
            return;
        }
        foreach (var catalog in current.Records.Catalogs.Where(catalog => catalog.Node != here))
        {
            var reason = Incompatible(catalog.Node) ? "The peer uses an incompatible Mango protocol window."
                : current.Nodes.GetValueOrDefault(catalog.Node) is null or { Removed: true } ? "The peer does not have active network enrollment."
                : catalog.Role != LocalRole.Contributor ? "The peer is not contributing."
                : catalog.SchedulingEpoch is null ? "The peer did not advertise a serving process."
                : catalog.ResourceState is not (null or ContributionState.Contributor) ? catalog.ContributionReason ?? "The peer paused contribution."
                : null;
            foreach (var deployment in catalog.Models.Where(model => MatchesRouteName(model, alias)))
                if (reason is not null || !current.Records.Models.Any(model => !model.Removed && model.Owner == catalog.Node && model.Deployment == deployment.Id))
                    log.Add("Catalog exclusion", reason ?? "This deployment is missing from the shared serving catalog.",
                        catalog.Node, RouteNodeName(catalog.Node), deployment.Id);
        }
    }

    private Guid? Suggest(InferenceShape shape)
    {
        var here = Snapshot.Self?.Id ?? Guid.Empty;
        return Candidates(shape).Where(item => item.Node != here && !item.ContextTooSmall && !item.Busy && !item.Displaces)
            .OrderByDescending(item => item.VerifiedFit).ThenByDescending(item => item.Exact)
            .ThenBy(item => item.NodeBusy).ThenByDescending(item => item.GenerationTokensPerSecond)
            .ThenByDescending(item => item.Loaded).FirstOrDefault()?.Node;
    }

    private async Task<Guid?> FindAlternateAsync(AlternateProbe probe, CancellationToken cancellation)
    {
        var current = Snapshot;
        var here = current.Self?.Id ?? Guid.Empty;
        var options = Candidates(probe.Shape).Where(item => item.Node != here && (probe.ContextRejections is null ||
            item.Epoch is null || !probe.ContextRejections.Contains(new(item.Node, item.Deployment, item.Epoch)))).OrderBy(item => item.ContextTooSmall)
            .ThenByDescending(item => item.VerifiedFit).ThenByDescending(item => item.Exact).ToArray();
        var uncertain = options.Length > 4;
        foreach (var option in options.Take(4))
            if (current.Nodes.TryGetValue(option.Node, out var peer) && !peer.Removed)
            {
                Interlocked.Increment(ref placementChecks);
                var reply = await SendAsync<PlacementCheckReply>(current, peer, "inference/eligible",
                    new PlacementCheck(probe.Key, option.Deployment, probe.Shape), cancellation, refresh: true);
                if (reply?.Body is { Eligible: true } state && !(state.ContextTooSmall ?? option.ContextTooSmall) &&
                    (!probe.RequireIdle || state is { Busy: not true, Displaces: not true }))
                    return peer.Id;
                uncertain |= reply?.Body is null;
            }
        return uncertain ? Guid.Empty : null;
    }

    private void Advise(ServingQueue.Work work, Guid node) => _ = AdviseAsync(work.Origin, work.Ticket.Request, node, stopping.Token);

    private async Task DisplaceAsync(string deployment, CancellationToken cancellation)
    {
        RecentService[] affected;
        lock (routing)
            affected = recentServices.Where(item => item.Ticket.Deployment == deployment && item.At >= clock.GetUtcNow().AddMinutes(-5))
                .GroupBy(item => (item.Origin, item.Ticket.Key, item.Ticket.Session)).Select(group => group.Last()).TakeLast(8).ToArray();
        foreach (var previous in affected)
        {
            if (Suggest(previous.Shape) is { } alternate)
                await AdviseAsync(previous.Origin, previous.Ticket.Request, alternate, cancellation);
        }
    }

    private async Task AdviseAsync(Guid origin, Guid request, Guid suggested, CancellationToken cancellation)
    {
        var current = Snapshot;
        var here = current.Self?.Id ?? Guid.Empty;
        if (origin == here)
            ReceiveAdvice(here, new(request, suggested));
        else if (current.Nodes.TryGetValue(origin, out var ingressNode) && !ingressNode.Removed)
            try { await SendAsync<object>(current, ingressNode, "inference/advice", new RouteAdvice(request, suggested), cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void ReceiveAdvice(Guid servingNode, RouteAdvice notice)
    {
        if (notice.Suggested == servingNode || !Snapshot.Nodes.TryGetValue(notice.Suggested, out var node) || node.Removed)
            return;
        lock (routing)
        {
            if (ingress.TryGetValue(notice.Request, out var item) && item.Attempts.LastOrDefault()?.Node == servingNode)
                advice[notice.Request] = (servingNode, notice.Suggested);
            affinity.Advise(notice.Request, servingNode, notice.Suggested);
        }
    }

    private Task DiscoverMissingAsync(CancellationToken cancellation)
    {
        lock (discoveryLock)
        {
            if (discovery is { IsCompleted: false })
                return discovery.WaitAsync(cancellation);
            var now = clock.GetUtcNow();
            if (now < discoverAfter)
                return Task.CompletedTask;
            discoverAfter = now.AddSeconds(10);
            discovery = SearchAsync();
            return discovery.WaitAsync(cancellation);
        }
    }

    private async Task SearchAsync()
    {
        Interlocked.Increment(ref discoveryRuns);
        try
        {
            var results = await DiscoverAsync(null, stopping.Token);
            var current = Snapshot;
            var identity = current.Records.Identity;
            if (identity is null)
                return;
            await Parallel.ForEachAsync(results.Where(item => item.Compatible && item.Peer.Identity == identity), new ParallelOptions
            {
                MaxDegreeOfParallelism = 8, CancellationToken = stopping.Token
            }, async (result, token) =>
            {
                var peer = current.Nodes.GetValueOrDefault(result.Peer.Node) ??
                    new PeerNode(result.Peer.Node, result.Peer.Device, "Mango", result.Address, identity.Generation, identity.Generation, "");
                if (!peer.Removed)
                    await ReconcileOneAsync(peer with { Address = result.Address }, token);
            });
        }
        catch (Exception error) when (error is IOException or PeerFailure or OperationCanceledException) { }
    }
}
