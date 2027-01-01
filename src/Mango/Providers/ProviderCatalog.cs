using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Mango.Host;
using Mango.Resources;
using Mango.Scheduling;

namespace Mango.Providers;

internal sealed record EndpointStatus(Guid Id, ProviderProfile Profile, ProviderMode Mode, string Address,
    Guid? CredentialReference, string? Executable, string? ModelFile, bool Online, string? Version,
    string? Error, DateTimeOffset? ObservedAt, bool CanLoad, bool CanUnload, bool CanStop, int? OwnedProcessId,
    int? MaxLoadedModels = null, bool CredentialNeeded = false, string? ConfigurationRevision = null,
    string? StrataControl = null, string? StrataModels = null, bool HostReserved = false, DateTimeOffset? LoadingSince = null)
{
    public bool ExclusiveHost => Profile == ProviderProfile.Strata;
    [JsonIgnore] public ProviderProfile NetworkProfile => WireProfile(Profile);
    [JsonIgnore] public int[]? ExactProcessIds { get; init; }

    internal static ProviderProfile WireProfile(ProviderProfile profile) =>
        profile is ProviderProfile.Strata or ProviderProfile.Basalt ? ProviderProfile.Generic : profile;
}

internal sealed record CatalogView(EndpointStatus[] Endpoints, Deployment[] Models, string? Selected, string? RecoveryWarning)
{
    // Compute once per inventory publication. Busy slots still belong in the denominator.
    internal int ServingSlots { get; } = Models.Where(model => model.Eligible)
        .Sum(model => model.SlotCapacity);
}
internal sealed record ProviderLifecycle(string DeploymentId, bool Loading, TimeSpan Elapsed);
internal sealed record ReleasedEndpoint(Guid Id, int? StoppedProcess);
internal sealed record ReleaseResult(ReleasedEndpoint[] Released, string? Error = null);
internal sealed record ServingPlacement(Deployment Model, EndpointStatus Endpoint, ResourceBudget? Budget, Workload Workload);
internal sealed record ExecutionResult(bool Settled, ProviderFailure? Failure, ProviderExecution? Timing,
    bool RetryBeforeSubmission = false);
internal sealed record StartExecution(AdmissionStatus Status, string? Reason,
    Func<HttpContext, CancellationToken, Task<ExecutionResult>>? Execute = null, string? Epoch = null, bool MemoryWait = false, bool OperationInProgress = false);

internal sealed partial class ProviderCatalog(string directory, ResourceProtection? resources = null, TimeProvider? time = null)
    : IAsyncDisposable, IServingBackend
{
    private sealed record Observation(ProviderInventory Inventory, string? Error, DateTimeOffset ObservedAt,
        bool AllocationFailed = false, bool CredentialNeeded = false, bool ConnectionRefused = false);

    private readonly SnapshotFile<ProviderSettings> store = new(Path.Combine(directory, "providers.json"), Validate);
    private sealed record ServedCapacity(string Identity, int Context, string[] LoadConfigurations);
    private readonly SnapshotFile<Dictionary<string, ServedCapacity>> capacities = new(
        Path.Combine(directory, "served-context.json"), values => values.Count <= ProviderLimits.MaxEndpoints * ProviderLimits.MaxModels &&
            values.All(pair => pair.Key.Length == 64 && pair.Value is { Identity.Length: 64, Context: > 0 and <= ProviderLimits.MaxContext,
                LoadConfigurations.Length: > 0 } && pair.Value.LoadConfigurations.All(value => value.Length == 64))
            ? null : "Invalid served context observations.");
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim operation = new(1);
    private readonly SemaphoreSlim input = new(16);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly ConcurrentDictionary<Guid, byte> pendingRefreshes = new();
    private readonly SemaphoreSlim reachabilityWake = new(0, 1);
    private readonly ConcurrentDictionary<Guid, ReachabilityRetry> reachabilityRetries = new();
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private sealed record ReachabilityRetry(Uri Address, long CheckedAt, TimeSpan Delay);
    private readonly ConcurrentDictionary<Guid, ProviderAdapter> adapters = [];
    private readonly Dictionary<Guid, Observation> observations = [];
    private readonly Dictionary<Guid, long> routingRefreshes = [];
    private readonly Dictionary<Guid, (CancellationTokenSource Stop, Task Work)> watchers = [];
    private readonly ConcurrentDictionary<string, Guid> uncertainModels = new();
    private CatalogView view = new([], [], null, null);
    private readonly ConcurrentDictionary<string, (Guid Endpoint, int Count)> activeModels = new();
    private ProviderExecution? lastExecution;
    private ProviderLifecycle? lastLifecycle;
    private sealed record ExclusiveLoad(Guid Endpoint, CancellationTokenSource Stop, DateTimeOffset Started);
    private volatile ExclusiveLoad? exclusiveLoad;
    public event Action? Changed;
    public event Action? AdmissionChanged;
    public ResourceProtection? Resources => resources;
    public int ServingSlots => Volatile.Read(ref view).ServingSlots;
    internal (Guid Endpoint, string Deployment)[] Unsettled =>
        uncertainModels.Select(item => (item.Value, item.Key)).ToArray();

    public bool HasUnsettled(string deployment) => uncertainModels.ContainsKey(deployment);
    internal CatalogView ResourceView
    {
        get
        {
            var snapshot = View;
            return snapshot with { Endpoints = snapshot.Endpoints.Select(endpoint => endpoint.ExclusiveHost
                ? endpoint with { ExactProcessIds = (adapters.GetValueOrDefault(endpoint.Id) as StrataAdapter)?.ObservedProcessIds() }
                : endpoint.Profile == ProviderProfile.Basalt && endpoint.Mode == ProviderMode.Managed
                    ? endpoint with { ExactProcessIds = (adapters.GetValueOrDefault(endpoint.Id) as BasaltAdapter)?.ObservedProcessIds() }
                    : endpoint).ToArray() };
        }
    }

    // A live Generic load needs confirmation across fresh snapshots after cancellation.
    private sealed class InterruptedLoad(long? liveGenericSince = null)
    {
        public long? LiveGenericSince { get; } = liveGenericSince;
        public long? FirstEmptyAt { get; set; }
    }
    private readonly ConcurrentDictionary<string, InterruptedLoad> uncertainLoads = new();
    internal bool HasUnsettledLoad(string deployment) => uncertainLoads.ContainsKey(deployment);
    internal bool HasUnsettledWork(EndpointStatus endpoint) =>
        uncertainModels.Any(item => endpoint.ExclusiveHost || item.Value == endpoint.Id);

    internal void RestoreUnsettled(Guid endpoint, string deployment, bool loading = false)
    {
        if (adapters.ContainsKey(endpoint))
        {
            uncertainModels[deployment] = endpoint;
            if (loading) uncertainLoads[deployment] = new();
        }
    }

    internal void ConfirmReleased(Guid endpoint, bool includeYolo = true)
    {
        foreach (var item in uncertainModels.Where(item => item.Value == endpoint && (includeYolo || !IsYolo(item.Key))))
        {
            uncertainModels.TryRemove(item.Key, out _);
            uncertainLoads.TryRemove(item.Key, out _);
        }
    }

    private bool IsYolo(string id) => View.Models.Any(model => model.Id == id && model.Yolo);

    public CatalogView View
    {
        get
        {
            var snapshot = Volatile.Read(ref view);
            return activeModels.IsEmpty ? snapshot : snapshot with
            {
                Models = snapshot.Models.Select(model => activeModels.TryGetValue(model.Id, out var work)
                    ? model with { ActiveRequests = work.Count } : model).ToArray()
            };
        }
    }
    public ProviderExecution? LastExecution => Volatile.Read(ref lastExecution);
    internal event Action<string, bool, int, string>? LifecycleFailed;
    internal Func<string, Workload, string, Action<BenchmarkResult?, int?, string?>?>? BeginBenchmarkLog { get; set; }
    public ProviderLifecycle? LastLifecycle => Volatile.Read(ref lastLifecycle);
    public void ClearPrivateExecution() => Volatile.Write(ref lastExecution, null);

    public async Task InitializeAsync()
    {
        await store.LoadAsync(ProviderSettings.Empty);
        await capacities.LoadAsync([]);
        if (!LocalSettings.ContributionSupported && store.Value.Endpoints.Length != 0)
            throw new InvalidDataException("Leech-only platforms cannot load local providers.");
        foreach (var endpoint in store.Value.Endpoints)
            adapters[endpoint.Id] = CreateAdapter(endpoint);
        Publish();
    }

    public async Task RunAsync(CancellationToken stopping, bool refreshInventory = true)
    {
        using var reachabilityLifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var reachability = RunReachabilityAsync(reachabilityLifetime.Token);
        try
        {
            if (refreshInventory)
                await RefreshAsync(null, stopping);
            var idleCheckInterval = TimeSpan.FromSeconds(10);
            var lastInventory = clock.GetTimestamp();
            var lastIdleCheck = lastInventory;
            while (!stopping.IsCancellationRequested)
            {
                var reserved = View.Endpoints.Any(endpoint => endpoint.HostReserved);
                if (reserved && clock.GetElapsedTime(lastIdleCheck) >= idleCheckInterval)
                {
                    await ReleaseIdleStrataAsync(stopping);
                    lastIdleCheck = clock.GetTimestamp();
                }
                // An event on one endpoint must not postpone discovery on all the others.
                var wait = ProviderLimits.InventoryInterval - clock.GetElapsedTime(lastInventory);
                if (wait <= TimeSpan.Zero)
                {
                    await RefreshAsync(null, stopping);
                    lastInventory = clock.GetTimestamp();
                    continue;
                }
                if (reserved && wait > idleCheckInterval)
                    wait = idleCheckInterval;
                if (!await WaitForWakeAsync(wake, wait, stopping))
                    continue;
                await Task.Delay(ProviderLimits.RefreshCoalesceInterval, clock, stopping);
                foreach (var id in pendingRefreshes.Keys)
                {
                    await operation.WaitAsync(stopping);
                    try
                    {
                        if (!pendingRefreshes.TryRemove(id, out _))
                            continue;
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                        timeout.CancelAfter(ProviderLimits.ControlTimeout);
                        try
                        {
                            if (adapters.ContainsKey(id))
                                await RefreshOneAsync(id, timeout.Token);
                        }
                        catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
                    }
                    finally { ReleaseOperation(); }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            await reachabilityLifetime.CancelAsync();
            await reachability;
        }
    }

    public async Task<EndpointStatus> ConfigureAsync(EndpointUpdate input, CancellationToken cancellation, Guid? registration = null,
        bool automatic = false)
    {
        if (!LocalSettings.ContributionSupported)
            throw new ProviderFailure(409, "Leech-only platforms cannot configure local providers.");
        await EnterConfigurationAsync(automatic, cancellation);
        try
        {
            var current = store.Value;
            var previous = current.Endpoints.FirstOrDefault(endpoint => endpoint.Id == input.Id);
            if (input.ExpectedConfiguration is not null && (previous is null || ConfigurationRevision(previous) != input.ExpectedConfiguration))
                throw new ProviderFailure(409, "This provider changed elsewhere. Review its current settings.", code: "conflict");
            if (input.Id.HasValue && previous is null)
                throw new ProviderFailure(404, "Provider endpoint does not exist.");
            if (previous is null && current.Endpoints.Length >= ProviderLimits.MaxEndpoints)
                throw new ProviderFailure(409, "The local provider registration limit was reached.");
            if (!Enum.IsDefined(input.Profile) || !Enum.IsDefined(input.Mode))
                throw new ProviderFailure(400, "Choose a supported provider profile and management mode.");
            if (input.Token is { Length: > ProviderLimits.MaxTokenLength } ||
                input.Token?.Any(character => character < '!' || character > '~') == true ||
                input.ClearToken && !string.IsNullOrEmpty(input.Token))
                throw new ProviderFailure(400, "Enter one valid provider bearer token or clear the saved token.");
            var address = NormalizeAddress(string.IsNullOrWhiteSpace(input.Address) ? DefaultAddress(input.Profile) : input.Address);
            if (automatic && previous?.Address == address && previous.Profile == input.Profile)
                return View.Endpoints.Single(item => item.Id == previous.Id);
            if (automatic && (!new Uri(address).IsLoopback || previous is { Mode: ProviderMode.Managed } or { ProtectedToken: not null }))
                throw new ProviderFailure(412, "Approve the provider address and any credentials or process access on the owning host.");
            var endpoint = new ProviderEndpoint(previous?.Id ?? registration ?? Guid.NewGuid(), input.Profile, input.Mode, address,
                input.ClearToken ? null : !string.IsNullOrEmpty(input.Token) ? ProviderSecrets.Protect(input.Token)
                    : previous?.Address == address && previous.Profile == input.Profile ? previous.ProtectedToken : null,
                BlankToNull(input.Executable), BlankToNull(input.ModelFile), BlankToNull(input.StrataControl), BlankToNull(input.StrataModels));
            ValidateEndpoint(endpoint);
            if (previous is not null && previous != endpoint && OwnsRuntime(adapters[endpoint.Id]))
                throw new ProviderFailure(409, "Stop the process Mango started before changing this registration.");
            if (previous != endpoint && WorkInProgress(endpoint.Id))
                throw new ProviderFailure(automatic ? 423 : 409, "Wait for work on this provider to settle before changing its registration.");
            if (previous != endpoint && uncertainModels.Values.Contains(endpoint.Id))
                throw new ProviderFailure(409, "Confirm the provider has stopped the prior request before changing its registration.");
            if (current.Endpoints.Any(existing => existing.Id != endpoint.Id && existing.Address == endpoint.Address))
                throw new ProviderFailure(409, "This provider address is already registered.");
            await store.UpdateAsync(value => value with
            {
                Endpoints = value.Endpoints.Where(item => item.Id != endpoint.Id).Append(endpoint).ToArray()
            }, cancellation);
            if (previous != endpoint)
            {
                reachabilityRetries.TryRemove(endpoint.Id, out _);
                await StopWatchAsync(endpoint.Id);
                adapters[endpoint.Id] = CreateAdapter(endpoint);
                observations.Remove(endpoint.Id);
                Publish();
            }
            if (automatic)
                SignalRefresh(endpoint.Id);
            else
                await RefreshOneAsync(endpoint.Id, cancellation);
            return View.Endpoints.Single(item => item.Id == endpoint.Id);
        }
        finally { ReleaseOperation(); }
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellation, bool automatic = false)
    {
        await EnterConfigurationAsync(automatic, cancellation);
        try
        {
            if (!adapters.TryGetValue(id, out var adapter))
                throw new ProviderFailure(404, "Provider endpoint does not exist.");
            if (automatic && store.Value.Endpoints.Single(item => item.Id == id) is
                { Mode: ProviderMode.Managed } or { ProtectedToken: not null })
                throw new ProviderFailure(412, "Confirm disabling this provider on the owning host.");
            if (OwnsRuntime(adapter))
                throw new ProviderFailure(409, "Stop the process Mango started before removing this registration.");
            if (WorkInProgress(id))
                throw new ProviderFailure(automatic ? 423 : 409, "Wait for work on this provider to settle before removing it.");
            if (uncertainModels.Values.Contains(id))
                throw new ProviderFailure(409, "Confirm the provider has stopped the prior request before removing it.");
            var modelIds = View.Models.Where(model => model.EndpointId == id).Select(model => model.Id).ToHashSet();
            await store.UpdateAsync(value => value with
            {
                Endpoints = value.Endpoints.Where(item => item.Id != id).ToArray(),
                Models = value.Models.Where(pair => !modelIds.Contains(pair.Key)).ToDictionary(),
                Selected = value.Selected is { } selected && modelIds.Contains(selected) ? null : value.Selected
            }, cancellation);
            adapters.TryRemove(id, out _);
            reachabilityRetries.TryRemove(id, out _);
            observations.Remove(id);
            routingRefreshes.Remove(id);
            await StopWatchAsync(id);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public async Task RefreshAsync(Guid? id, CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            if (id.HasValue && !adapters.ContainsKey(id.Value))
                throw new ProviderFailure(404, "Provider endpoint does not exist.");
            foreach (var endpoint in store.Value.Endpoints)
                if (!id.HasValue || id == endpoint.Id)
                    await RefreshOneAsync(endpoint.Id, cancellation);
        }
        finally { ReleaseOperation(); }
    }

    internal async Task RefreshRoutingOccupancyAsync(Deployment model, CancellationToken cancellation)
    {
        if (OccupancyRefreshCandidates(model).Length == 0)
            return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(400));
        try
        {
            await operation.WaitAsync(deadline.Token);
            try
            {
                await RefreshCachedOccupancyAsync(OccupancyRefreshCandidates(model), deadline.Token, coalesce: true);
            }
            finally { ReleaseOperation(); }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            foreach (var candidate in OccupancyRefreshCandidates(model))
                SignalRefresh(candidate.EndpointId);
        }
    }

    private Deployment[] OccupancyRefreshCandidates(Deployment target)
    {
        var snapshot = View;
        if (snapshot.Models.FirstOrDefault(model => model.Id == target.Id) is not { } current)
            return [];
        return RequiredReleases(snapshot, current, current.Model.Operations.FirstOrDefault())
            .Prepend(current).Where(CanRefreshOccupancy).ToArray();
    }

    private bool CanRefreshOccupancy(Deployment model) => !uncertainModels.Values.Contains(model.EndpointId) &&
        (model.Model.Instances.Any(instance => instance.ActiveRequests is > 0 && instance.AtCapacity) ||
         !model.Busy && model.Model.Instances.Any(instance => instance.Busy) && !WorkInProgress(model.EndpointId));

    // Call under the operation gate. Native busy is an observation, not a permanent
    // reservation: re-observe the actual blocker without discarding ownership fences.
    private async Task RefreshCachedOccupancyAsync(IEnumerable<Deployment> candidates, CancellationToken cancellation,
        bool coalesce = false)
    {
        foreach (var endpoint in candidates.Where(CanRefreshOccupancy).Select(model => model.EndpointId).Distinct())
        {
            var now = clock.GetTimestamp();
            if (coalesce && routingRefreshes.TryGetValue(endpoint, out var previous) &&
                clock.GetElapsedTime(previous, now) < ProviderLimits.RefreshCoalesceInterval)
                continue;
            if (coalesce) routingRefreshes[endpoint] = now;
            await RefreshOneAsync(endpoint, cancellation);
        }
    }

    public async Task EditAsync(ModelUpdate input, CancellationToken cancellation, bool automatic = false)
    {
        await EnterConfigurationAsync(automatic, cancellation);
        try
        {
            var model = Find(input.Id);
            if (model.Options.Revision != input.Revision)
                throw new ProviderFailure(409, "This model changed. Review its current values.", code: "conflict");
            var updated = new ModelOptions(BlankToNull(input.Alias), input.Ratings ?? [],
                input.ServedContext, input.EmbeddingDimensions, BlankToNull(input.EmbeddingFamily),
                input.MediaTokensPerItem, model.Options.Revision + 1, model.Options.ServingDisabled, model.Options.ServingOverride,
                AliasExplicit: true, Yolo: model.Yolo);
            ValidateModel(updated);
            RequireCompatibleAlias(model with { Options = updated }, View.Models);
            if (ModelServing.Of(model.Options) != ModelServing.Of(updated) && WorkInProgress(model.EndpointId))
                throw new ProviderFailure(423, "Wait for work on this provider to settle before changing its serving limits.");
            if (model.Options.ServedContext != updated.ServedContext)
                await ForgetContextAsync(model.Id, cancellation);
            await store.UpdateAsync(value => value with { Models = new(value.Models) { [model.Id] = updated } }, cancellation);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public Task SetServingAsync(string id, bool enabled, CancellationToken cancellation) =>
        UpdateServingAsync(() => [Find(id)], enabled, cancellation);

    public async Task SetYoloAsync(string id, ModelYoloUpdate update, CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            var model = Find(id);
            if (model.Options.Revision != update.Revision)
                throw new ProviderFailure(409, "This model's local settings changed. Refresh before changing YOLO mode.");
            if (update.Enabled && adapters[model.EndpointId] is StrataAdapter)
                throw new ProviderFailure(409, "Strata requires Mango's resource protection.");
            if (WorkInProgress(model.EndpointId))
                throw new ProviderFailure(423, "Wait for provider work to settle before changing YOLO mode.");
            await ForgetContextAsync(model.Id, cancellation);
            await store.UpdateAsync(value => value with
            {
                Models = new(value.Models) { [id] = model.Options with
                    { Yolo = update.Enabled, Revision = model.Options.Revision + 1 } }
            }, cancellation);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public Task SetProviderServingAsync(Guid id, bool enabled, CancellationToken cancellation) =>
        UpdateServingAsync(() =>
        {
            var catalog = View;
            if (!catalog.Endpoints.Any(item => item.Id == id))
                throw new ProviderFailure(404, "Provider endpoint does not exist.");
            return catalog.Models.Where(model => model.EndpointId == id).ToArray();
        }, enabled, cancellation);

    private async Task UpdateServingAsync(Func<Deployment[]> select, bool enabled, CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            var changed = select().Where(model => model.Options.ServingOverride != enabled).ToArray();
            if (changed.Length == 0) return;
            await store.UpdateAsync(value =>
            {
                var models = new Dictionary<string, ModelOptions>(value.Models);
                foreach (var model in changed)
                    models[model.Id] = model.Options with
                    {
                        ServingDisabled = !enabled, ServingOverride = enabled, Revision = model.Options.Revision + 1
                    };
                return value with { Models = models, Selected = !enabled && changed.Any(model => model.Id == value.Selected) ? null : value.Selected };
            }, cancellation);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public async Task ApplyRatingsAsync(string alias, Dictionary<string, int?> ratings, CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            var matches = View.Models.Where(item => item.Alias is not null && SameAlias(item.Alias, alias)).ToArray();
            if (matches.Length == 0)
                throw new ProviderFailure(404, "No deployments have this alias.");
            var updated = new Dictionary<string, ModelOptions>(store.Value.Models);
            foreach (var model in matches)
            {
                var values = new Dictionary<string, int?>(model.Options.Ratings, StringComparer.Ordinal);
                foreach (var rating in ratings)
                    values[rating.Key] = rating.Value;
                var next = model.Options with { Ratings = values, Revision = model.Options.Revision + 1 };
                ValidateModel(next);
                updated[model.Id] = next;
            }
            await store.UpdateAsync(value => value with { Models = updated }, cancellation);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public async Task SelectAsync(string? id, CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            if (id is not null)
            {
                var model = Find(id);
                RequireCompatibleAlias(model, View.Models);
                if (!model.Eligible)
                    throw new ProviderFailure(409, "Choose an addressable loaded model with a supported operation.");
            }
            await store.UpdateAsync(value => value with { Selected = id }, cancellation);
            Publish();
        }
        finally { ReleaseOperation(); }
    }

    public async Task ManageAsync(string id, bool load, CancellationToken cancellation, InferenceOperation? benchmark = null,
        InferenceOperation? requested = null, bool scheduled = false, Func<string, Task>? displaced = null, bool preserveMode = false)
    {
        if (benchmark.HasValue)
            await operation.WaitAsync(cancellation);
        else if (!await operation.WaitAsync(0, cancellation))
            throw new ProviderFailure(409, "A provider operation is in progress.");
        await ManageUnderGateAsync(id, load, cancellation, benchmark, requested, scheduled, displaced, preserveMode: preserveMode);
    }

    private async Task ManageUnderGateAsync(string id, bool load, CancellationToken cancellation,
        InferenceOperation? benchmark = null, InferenceOperation? requested = null, bool scheduled = false,
        Func<string, Task>? displaced = null, bool switching = false, bool preserveMode = false)
    {
        ResourceReservation? reservation = null;
        Deployment? target = null;
        ExclusiveLoad? loading = null;
        CancellationTokenSource? stop = null;
        var invoked = false;
        var confirmed = false;
        try
        {
            var model = Find(id);
            if (!load)
            {
                await RefreshCachedOccupancyAsync([model], cancellation);
                model = Find(id);
            }
            target = model;
            if (scheduled && resources?.ForcedBenchmarkHoldsServing == true)
                throw new ProviderFailure(503, ResourceProtection.ForcedBenchmarkWait, capacityWait: true);
            if (load && (scheduled || benchmark.HasValue) && model.ServingDisabled)
                throw new ProviderFailure(409, "Serving is disabled for this model.");
            var adapter = adapters[model.EndpointId];
            if (load && !model.Model.SupportsLoad || !load && !model.Model.SupportsUnload)
                throw new ProviderFailure(409, "The provider does not expose this lifecycle operation for the deployment.");
            if (load && !model.Model.Installed)
                throw new ProviderFailure(409, "This model is not confirmed installed.");
            if (load && model.Instance is not null)
                throw new ProviderFailure(409, "This deployment is already loaded.");
            if (!load && model.Instance is null && !adapter.OwnedProcessId.HasValue)
                throw new ProviderFailure(409, "The model is already unloaded or its state is unknown.");
            var endpoint = View.Endpoints.First(item => item.Id == model.EndpointId);
            var operationKind = benchmark ?? requested ?? model.Model.Operations.FirstOrDefault();
            if (load && (endpoint.Mode != ProviderMode.Managed || !endpoint.CanLoad))
                throw new ProviderFailure(409, "The provider does not authorize loading this deployment.");
            if (load && resources is { ServingAllowed: false })
                throw new ProviderFailure(503, resources.Status.Reason ?? "Turn on contribution before loading the model.");
            if (load && adapter is StrataAdapter)
            {
                if (!activeModels.IsEmpty)
                    throw new ProviderFailure(503, "Waiting for active work before reserving this computer for Strata.", capacityWait: true);
                stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                exclusiveLoad = loading = new(model.EndpointId, stop, DateTimeOffset.UtcNow);
                cancellation = stop.Token;
            }
            if (load && (benchmark.HasValue ? HasUnsettledWork(endpoint) : !uncertainModels.IsEmpty))
                throw new ProviderFailure(409, "Mango has not confirmed that the prior request stopped.", capacityWait: true);
            if (load)
            {
                if (adapter is LlamaAdapter llama)
                    llama.CheckLaunchFiles();
                CheckStartupWork(model, View, load: true);
                await PrepareResidencyAsync(model, displaced, cancellation, loading, operationKind, allowCapacitySwap: scheduled, preserveMode: preserveMode);
            }
            else if (!switching)
                CheckStartupWork(model, View, load: false);
            if (!load && (model.Busy || model.Model.Instances.Any(instance => instance.Busy)) || HasUnsettledWork(endpoint))
                throw new ProviderFailure(409, "Work on this provider must settle before changing model state.", capacityWait: true);
            if (load && resources is not null)
            {
                reservation = resources.TryAdmit(model, endpoint, new(operationKind, 1), ResourceWork.Load,
                    profiling: benchmark.HasValue, additionalLoad: LocalResidents(View, model).Any(),
                    providerManagedFit: UsesProviderLanes(View, model)).Require();
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation,
                reservation?.Cancellation ?? CancellationToken.None);
            var started = Stopwatch.GetTimestamp();
            invoked = true;
            if (load)
            {
                await adapter.LoadAsync(model.Model, model.Yolo ? null : model.Options.ServedContext, linked.Token);
                if (adapter.OwnedProcessId.HasValue)
                    Publish();
            }
            else
                await adapter.UnloadAsync(model.Model, cancellation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            try
            {
                do
                {
                    await RefreshOneAsync(model.EndpointId, timeout.Token);
                    if (load && observations.GetValueOrDefault(model.EndpointId)?.AllocationFailed == true)
                        throw new ProviderFailure(503, "The provider reported a failed memory allocation during load.", true);
                    var observedEndpoint = View.Endpoints.First(status => status.Id == model.EndpointId);
                    var observed = View.Models.FirstOrDefault(item => item.Id == id);
                    if (load ? observedEndpoint.Online && observed?.Instance is not null
                        : observedEndpoint.Online && observed?.Instance is null ||
                          !observedEndpoint.Online && !adapter.OwnedProcessId.HasValue &&
                          observedEndpoint.Profile is ProviderProfile.LlamaSingle or ProviderProfile.LlamaEmbedding)
                    {
                        Volatile.Write(ref lastLifecycle, new(id, load, Stopwatch.GetElapsedTime(started)));
                        reservation?.Complete();
                        if (!load && adapter is StrataAdapter)
                            SettleReleased(model.EndpointId);
                        confirmed = true;
                        return;
                    }
                    await Task.Delay(500, timeout.Token);
                } while (true);
            }
            catch (OperationCanceledException) when (!linked.IsCancellationRequested)
            {
                throw new ProviderFailure(502, "Mango could not confirm the requested model state.");
            }
        }
        catch (ProviderFailure error) when (error.Status is >= 500 or 409)
        {
            if (invoked)
                LifecycleFailed?.Invoke(id, load, error.Status, error.Message);
            if (load && error.Code == "load_rejected")
            {
                reservation?.ReleaseUnstarted();
                reservation = null;
                invoked = false;
            }
            if (target is not null)
                SignalRefresh(target.EndpointId);
            if (error.AllocationFailure && reservation is not null)
            {
                await resources!.AllocationFailedAsync(reservation);
                if (View.Endpoints.First(item => item.Id == target!.EndpointId).Executable is not null &&
                    !adapters[target!.EndpointId].OwnedProcessId.HasValue &&
                    (resources.Observation?.Workers.GetValueOrDefault(target.EndpointId)?.Processes
                        .All(pid => !WindowsObservation.ProcessExists(pid)) ?? true))
                    reservation.Complete();
            }
            throw;
        }
        catch (OperationCanceledException)
        {
            if (target is not null)
                SignalRefresh(target.EndpointId);
            if (!cancellation.IsCancellationRequested && reservation?.Cancellation.IsCancellationRequested == true)
            {
                const string reason = "Mango withdrew local resources during model loading.";
                if (invoked)
                    LifecycleFailed?.Invoke(id, load, 503, reason);
                throw new ProviderFailure(503, reason);
            }
            throw;
        }
        catch (ProviderFailure error) when (invoked)
        {
            LifecycleFailed?.Invoke(id, load, error.Status, error.Message);
            throw;
        }
        catch (Exception error) when (invoked && error is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        {
            LifecycleFailed?.Invoke(id, load, 502, error is UnauthorizedAccessException
                ? "The operating system denied access while changing the provider state."
                : "Mango encountered a local I/O or system error while changing the provider state.");
            throw;
        }
        finally
        {
            if (load && !confirmed && invoked && target is not null && adapters[target.EndpointId] is StrataAdapter { Reserved: true } failed)
            {
                using var cleanup = new CancellationTokenSource(StrataAdapter.ReleaseTimeout);
                try { await ReleaseStrataAsync(target.EndpointId, failed, cleanup.Token); }
                catch (Exception error) when (error is ProviderFailure or OperationCanceledException) { }
            }
            if (reservation is not null)
            {
                if (!invoked)
                    reservation.Complete();
                else if (reservation.Running && target is not null)
                {
                    if (adapters[target.EndpointId] is StrataAdapter { Reserved: false } or BasaltAdapter { OwnedProcessId: null })
                        reservation.Complete();
                    else
                    {
                        uncertainModels[id] = target.EndpointId;
                        if (load)
                            uncertainLoads[id] = new(adapters[target.EndpointId] is LmStudioAdapter { Generic: true }
                                ? clock.GetTimestamp() : null);
                        Publish();
                        SignalRefresh(target.EndpointId);
                    }
                }
                reservation.Dispose();
            }
            if (loading is not null)
            {
                exclusiveLoad = null;
                stop!.Dispose();
                if (View.Endpoints.Any(endpoint => endpoint.Id == loading.Endpoint && endpoint.LoadingSince.HasValue))
                    Publish();
            }
            if (!switching)
            {
                if (scheduled && !invoked)
                    operation.Release();
                else
                    ReleaseOperation();
            }
        }
    }

    private static bool OwnsRuntime(ProviderAdapter adapter) =>
        adapter is StrataAdapter strata ? strata.Reserved : adapter.OwnedProcessId.HasValue;

    internal static string? ExclusiveBlocker(CatalogView snapshot, EndpointStatus endpoint)
    {
        if (snapshot.Endpoints.Any(other => other.Id != endpoint.Id && other.HostReserved))
            return "Waiting for Strata to release this computer.";
        if (endpoint.ExclusiveHost && snapshot.Models.Any(model =>
            model.Instance is not null && model.Model.Origin != ModelOrigin.LmLink &&
            snapshot.Endpoints.Any(other => other.Id == model.EndpointId && other.Mode == ProviderMode.Attached)))
            return AttachedStrataBlocker;
        return null;
    }

    private const string AttachedStrataBlocker = "Unload the attached provider's model or let Mango manage that provider before starting Strata.";
    internal const string ReleaseDeadline = "Mango could not settle and release every managed provider before the cancellation deadline.";

    private static bool DifferentLocalMode(Deployment first, Deployment second) =>
        first.Yolo != second.Yolo && first.Model.Origin != ModelOrigin.LmLink && second.Model.Origin != ModelOrigin.LmLink;

    internal static bool NeedsModeSwitch(CatalogView snapshot, Deployment target) =>
        snapshot.Models.Any(model => model.Instance is not null && DifferentLocalMode(model, target));

    private bool OtherModeHasWork(CatalogView snapshot, Deployment target) =>
        snapshot.Models.Any(model => DifferentLocalMode(model, target) &&
            (activeModels.ContainsKey(model.Id) || HasUnsettled(model.Id) || model.Model.Instances.Any(instance => instance.Busy) ||
                StartupBlocker(model, snapshot, load: false) is not null));

    internal const string ModeSwitchWait = "Waiting for the other resource mode to release its resident models.";
    internal const string BenchmarkModeSwitch = "benchmark_mode_switch";

    private static IEnumerable<Deployment> LocalResidents(CatalogView snapshot, Deployment target) =>
        snapshot.Models.Where(model => model.Id != target.Id && model.Instance is not null &&
            model.Model.Origin != ModelOrigin.LmLink && target.Model.Origin != ModelOrigin.LmLink);

    // Lane promises apply only within one explicit provider-managed residency domain.
    internal static bool UsesProviderLanes(CatalogView snapshot, Deployment target)
    {
        var endpoint = snapshot.Endpoints.First(item => item.Id == target.EndpointId);
        return endpoint is { Profile: ProviderProfile.Generic, Mode: ProviderMode.Managed,
                ExclusiveHost: false, MaxLoadedModels: > 0 } && target.Model.ResidencyLane is not null &&
            LocalResidents(snapshot, target).All(model => model.EndpointId == target.EndpointId &&
                model.Model.ResidencyLane is not null && !DifferentLocalMode(model, target));
    }

    private Deployment[] RequiredReleases(CatalogView snapshot, Deployment target, InferenceOperation operationKind)
    {
        var residents = LocalResidents(snapshot, target).ToArray();
        var otherMode = residents.Where(model => DifferentLocalMode(model, target)).ToArray();
        if (otherMode.Length != 0 || target.Instance is not null) return otherMode;
        var endpoint = snapshot.Endpoints.First(item => item.Id == target.EndpointId);
        var sameProvider = residents.Where(item => item.EndpointId == endpoint.Id).ToArray();
        if (UsesProviderLanes(snapshot, target))
            return sameProvider.Where(item => item.Model.ResidencyLane == target.Model.ResidencyLane).ToArray();
        if (endpoint.MaxLoadedModels is { } slots && sameProvider.Length >= slots && sameProvider.Length > 0)
            return target.Yolo ? residents.Where(item => item.Yolo).ToArray() : [Victim(sameProvider)];
        if (target.Yolo || residents.Length == 0 || resources?.AdditionalLoadFits(target, operationKind) == true)
            return [];
        return [Victim(residents)];

        Deployment Victim(Deployment[] choices) => choices.OrderByDescending(model => model.Model.SupportsUnload &&
                snapshot.Endpoints.Any(owner => owner.Id == model.EndpointId && owner.Mode == ProviderMode.Managed && owner.CanUnload))
            .ThenBy(model => model.Busy || model.Instance!.Busy).ThenByDescending(model => model.EndpointId == endpoint.Id)
            .ThenByDescending(model => model.Model.ArtifactBytes).First();
    }

    private async Task PrepareResidencyAsync(Deployment target, Func<string, Task>? displaced,
        CancellationToken cancellation, ExclusiveLoad? loading = null, InferenceOperation? operationKind = null,
        bool allowCapacitySwap = true, bool preserveMode = false)
    {
        if (preserveMode && NeedsModeSwitch(View, target))
            throw new ProviderFailure(503, ModeSwitchWait, capacityWait: true, code: BenchmarkModeSwitch);
        await PrepareExclusiveAsync(target, displaced, cancellation, loading);
        while (true)
        {
            await RefreshCachedOccupancyAsync(OccupancyRefreshCandidates(target), cancellation);
            var snapshot = View;
            if (preserveMode && NeedsModeSwitch(snapshot, target))
                throw new ProviderFailure(503, ModeSwitchWait, capacityWait: true, code: BenchmarkModeSwitch);
            if (OtherModeHasWork(snapshot, target))
                throw new ProviderFailure(503, ModeSwitchWait, capacityWait: true);
            var residents = RequiredReleases(snapshot, target, operationKind ?? target.Model.Operations.FirstOrDefault());
            if (residents.Length == 0) return;
            if (!allowCapacitySwap && residents.All(resident => !DifferentLocalMode(resident, target)))
                throw new ProviderFailure(409, "Release a resident model before loading this deployment.");
            if (resources is { ServingAllowed: false })
                throw new ProviderFailure(503, ModeSwitchWait, capacityWait: true);
            foreach (var resident in residents)
            {
                var owner = snapshot.Endpoints.First(endpoint => endpoint.Id == resident.EndpointId);
                if (owner.Mode != ProviderMode.Managed || !owner.CanUnload || !owner.CanLoad ||
                    !resident.Model.SupportsUnload || !resident.Model.SupportsLoad)
                    throw new ProviderFailure(503, $"Mango cannot swap {resident.Model.DisplayName} because its provider cannot unload and reload it.",
                        code: "mode_switch_lifecycle");
                if (resident.Busy || resident.Model.Instances.Any(instance => instance.Busy) ||
                    HasUnsettledWork(owner) || startupWork.ContainsKey(owner.Id) ||
                    await adapters[owner.Id].CheckIdleAsync(resident.Model, cancellation) == false)
                    throw new ProviderFailure(503, ModeSwitchWait, capacityWait: true);
            }
            foreach (var resident in residents)
            {
                if (!View.Models.Any(model => model.Id == resident.Id && model.Instance is not null))
                    continue;
                await ManageUnderGateAsync(resident.Id, false, cancellation, switching: true);
                if (displaced is not null)
                    await displaced(resident.Id);
            }
            if (resources is not null && LocalResidents(View, target).Any())
                await resources.WaitForObservationAsync(cancellation);
        }
    }

    private async Task PrepareExclusiveAsync(Deployment target, Func<string, Task>? displaced,
        CancellationToken cancellation, ExclusiveLoad? loading = null)
    {
        var exclusive = adapters[target.EndpointId] is StrataAdapter;
        var held = View.Endpoints.Where(endpoint => endpoint.HostReserved &&
            (endpoint.Id != target.EndpointId || exclusive && target.Instance is null)).ToArray();
        if (!exclusive && held.Length == 0)
            return;
        if (!activeModels.IsEmpty)
            throw new ProviderFailure(503, "Waiting for active work before switching providers on this computer.", capacityWait: true);
        if (loading is not null)
            Publish();
        foreach (var endpoint in held)
        {
            var residents = View.Models.Where(model => model.EndpointId == endpoint.Id && model.Instance is not null).ToArray();
            await ReleaseStrataAsync(endpoint.Id, (StrataAdapter)adapters[endpoint.Id], cancellation);
            foreach (var resident in residents)
                if (displaced is not null) await displaced(resident.Id);
        }
        if (!exclusive)
            return;

        var others = View.Endpoints.Where(endpoint => !endpoint.ExclusiveHost).ToArray();
        foreach (var endpoint in others)
            await RefreshOneAsync(endpoint.Id, cancellation);
        var snapshot = View;
        var residentsToDrain = snapshot.Models.Where(model => model.EndpointId != target.EndpointId &&
            model.Instance is not null && model.Model.Origin != ModelOrigin.LmLink).ToArray();
        foreach (var resident in residentsToDrain)
        {
            var owner = snapshot.Endpoints.First(endpoint => endpoint.Id == resident.EndpointId);
            if (owner.Mode == ProviderMode.Attached)
                throw new ProviderFailure(503, AttachedStrataBlocker, code: "strata_attached_resident");
            if (resident.Busy || resident.Instance!.Busy || uncertainModels.Count != 0 || !owner.CanUnload || !resident.Model.SupportsUnload)
                throw new ProviderFailure(503, "Waiting for the managed provider to become idle and release its model.", capacityWait: true);
        }
        foreach (var resident in residentsToDrain)
        {
            if (View.Models.Any(model => model.Id == resident.Id && model.Instance is not null))
                await ManageUnderGateAsync(resident.Id, false, cancellation, switching: true);
            if (displaced is not null) await displaced(resident.Id);
        }
        if (others.Any(endpoint => adapters[endpoint.Id].OwnedProcessId.HasValue) ||
            View.Models.Any(model => model.EndpointId != target.EndpointId && model.Instance is not null && model.Model.Origin != ModelOrigin.LmLink))
            throw new ProviderFailure(503, "Mango could not verify that all other providers released this computer.", capacityWait: true);
        if (residentsToDrain.Length != 0 && resources is not null)
            await resources.WaitForObservationAsync(cancellation);
    }

    private async Task ReleaseStrataAsync(Guid id, StrataAdapter strata, CancellationToken cancellation)
    {
        await strata.StopAsync(cancellation);
        SettleReleased(id);
        await RefreshOneAsync(id, cancellation);
        if (resources is not null)
            await resources.WaitForObservationAsync(cancellation);
    }

    private void SettleReleased(Guid endpoint)
    {
        foreach (var item in uncertainModels.Where(item => item.Value == endpoint))
            resources?.ConfirmSettled(item.Key);
        ConfirmReleased(endpoint);
    }

    private async Task ReleaseIdleStrataAsync(CancellationToken cancellation)
    {
        if (!await operation.WaitAsync(0, cancellation))
            return;
        try
        {
            foreach (var endpoint in View.Endpoints.Where(item => item.HostReserved))
                if (adapters[endpoint.Id] is StrataAdapter strata && strata.IsIdleExpired &&
                    !WorkInProgress(endpoint.Id, includeUncertain: false))
                    try { await ReleaseStrataAsync(endpoint.Id, strata, cancellation); }
                    catch (ProviderFailure) { }
        }
        finally { ReleaseOperation(); }
    }

    public async Task StopAsync(Guid id, CancellationToken cancellation)
    {
        if (exclusiveLoad is { } loading && loading.Endpoint == id)
        {
            try { await loading.Stop.CancelAsync(); }
            catch (ObjectDisposedException) { }
            await operation.WaitAsync(cancellation);
        }
        else if (!await operation.WaitAsync(0, cancellation))
            throw new ProviderFailure(409, "A provider operation is in progress.");
        try
        {
            if (!adapters.TryGetValue(id, out var adapter))
                throw new ProviderFailure(404, "Provider endpoint does not exist.");
            if (WorkInProgress(id, includeUncertain: false))
                throw new ProviderFailure(409, "Wait for active work before stopping this provider.");
            if (adapter is StrataAdapter strata)
                await ReleaseStrataAsync(id, strata, cancellation);
            else
            {
                await adapter.StopAsync(cancellation);
                await RefreshOneAsync(id, cancellation);
            }
        }
        finally { ReleaseOperation(); }
    }

    public async Task<InferenceRequest> ReadInferenceAsync(InferenceOperation operationKind, HttpContext context,
        CancellationToken cancellation)
    {
        if (!await input.WaitAsync(0, cancellation))
            throw new ProviderFailure(429, "The local request input limit is busy.");
        try { return await InferenceRequest.ReadAsync(operationKind, context.Request, cancellation); }
        finally { input.Release(); }
    }

    public bool UnsupportedInputs(InferenceShape shape, string id) =>
        View.Models.FirstOrDefault(model => model.Id == id) is { Online: true, Instance: not null } model &&
        shape.Inputs.Any(input => !model.Model.Inputs.Contains(input));

    public ServingPlacement? Placement(InferenceShape shape, string id) => Placement(shape, id, out _);

    internal ServingPlacement? Placement(InferenceShape shape, string id, out string? refusal)
    {
        var snapshot = View;
        var model = snapshot.Models.FirstOrDefault(item => item.Id == id);
        refusal = model switch
        {
            null => "The deployment is missing from the provider inventory.",
            { ServingDisabled: true } => "Serving is disabled for this deployment.",
            _ when model.Model.ServingUnavailable is { } reason => reason,
            _ when !model.AcceptsIdentifier(shape.Alias) => "The deployment no longer serves this name.",
            _ when !model.Model.Installed => "The provider has not confirmed the model is installed.",
            _ when !model.Model.Operations.Contains(shape.Operation) => "The deployment does not support this inference operation.",
            _ => shape.FitRejection(model.Instance is null && model.Model.DiscoveryInputs is { } discovery
                ? model.Model.Inputs.Concat(discovery).ToArray() : model.Model.Inputs,
                model.Model.ClientTools, model.Model.StructuredOutput)
        };
        if (model is null || refusal is not null)
            return null;
        var endpoint = snapshot.Endpoints.First(item => item.Id == model.EndpointId);
        if (!model.Eligible && !(endpoint.Mode == ProviderMode.Managed && endpoint.CanLoad && model.Model.SupportsLoad))
        {
            refusal = "The deployment is not loaded or authorized to load.";
            return null;
        }
        if (resources is not null && !resources.IsAvailable(model, endpoint, shape.Operation))
        {
            refusal = resources.Readiness(model, endpoint, shape.Operation).Reason;
            return null;
        }
        return new(model, endpoint, null, shape.Demand(model.Context));
    }

    public bool Conflicts(ServingPlacement a, ServingPlacement b)
    {
        if (DifferentLocalMode(a.Model, b.Model) || a.Endpoint.ExclusiveHost || b.Endpoint.ExclusiveHost)
            return true;
        if (a.Model.Id == b.Model.Id) return true;
        if (a.Endpoint.Id == b.Endpoint.Id && a.Model.Model.ResidencyLane is { } lane &&
            b.Model.Model.ResidencyLane is { } otherLane && lane != otherLane &&
            UsesProviderLanes(View, a.Model) && UsesProviderLanes(View, b.Model))
            return false;
        if (a.Model.Instance is null && WouldDisplace(a) || b.Model.Instance is null && WouldDisplace(b))
            return true;
        return a.Endpoint.Id == b.Endpoint.Id && !a.Model.Yolo && !b.Model.Yolo &&
            (a.Model.Instance is null || b.Model.Instance is null);
    }

    public bool NeedsPreparation(ServingPlacement placement)
    {
        var current = View;
        return placement.Model.Instance is null || NeedsModeSwitch(current, placement.Model) ||
            current.Endpoints.Any(endpoint => endpoint.Id != placement.Endpoint.Id && endpoint.HostReserved);
    }

    public bool WouldDisplace(ServingPlacement placement)
    {
        var current = View;
        var endpoint = placement.Endpoint;
        if (NeedsModeSwitch(current, placement.Model) || current.Endpoints.Any(other => other.Id != endpoint.Id && other.HostReserved))
            return true;
        if (placement.Model.Instance is not null)
            return false;
        return endpoint.ExclusiveHost && LocalResidents(current, placement.Model).Any() ||
            RequiredReleases(current, placement.Model, placement.Workload.Operation).Length > 0;
    }

    public async Task PreparePlacementAsync(ServingPlacement placement, Func<string, Task> displaced,
        CancellationToken cancellation)
    {
        if (resources?.ForcedBenchmarkHoldsServing == true)
            throw new ProviderFailure(503, ResourceProtection.ForcedBenchmarkWait, capacityWait: true);
        if (!await operation.WaitAsync(0, cancellation))
            throw new ProviderFailure(409, "A provider operation is in progress.", capacityWait: true);
        var target = View.Models.FirstOrDefault(item => item.Id == placement.Model.Id);
        if (target is not null && target.Instance is null)
        {
            await ManageUnderGateAsync(placement.Model.Id, true, cancellation, requested: placement.Workload.Operation,
                scheduled: true, displaced: displaced);
            return;
        }
        try { await PrepareResidencyAsync(target ?? throw new ProviderFailure(404, "Deployment disappeared."), displaced, cancellation); }
        finally { ReleaseOperation(); }
    }

    public StartExecution TryStart(InferenceRequest payload, string id)
    {
        if (!operation.Wait(0))
            return new(AdmissionStatus.Wait, "A provider operation is in progress.", OperationInProgress: true);
        try
        {
            var placement = Placement(payload.Shape, id);
            if (placement is null)
                return new(AdmissionStatus.Unavailable, "The local deployment cannot serve this request.");
            var model = placement.Model;
            var snapshot = View;
            if (StartupBlocker(model, snapshot, load: false) is { } startup)
            {
                SignalRefresh(startup);
                return new(AdmissionStatus.Wait, StartupWorkWait);
            }
            var otherModeBusy = OtherModeHasWork(snapshot, model);
            // A cold request can be waiting on an interrupted load at a different endpoint.
            if ((model.Instance is null || otherModeBusy) && !uncertainModels.IsEmpty)
                foreach (var endpointId in uncertainModels.Values.Distinct())
                    SignalRefresh(endpointId);
            if (model.Instance?.AtCapacity == true || otherModeBusy) SignalRefresh(model.EndpointId);
            if (NeedsModeSwitch(snapshot, model) || otherModeBusy)
                return new(AdmissionStatus.Wait, ModeSwitchWait);
            if (ExclusiveBlocker(snapshot, placement.Endpoint) is { } blocker)
                return new(AdmissionStatus.Wait, blocker);
            if (HasUnsettled(id) || !model.Eligible || model.AtCapacity)
                return new(AdmissionStatus.Wait, "The deployment is loading or busy.");
            ResourceReservation? reservation = null;
            if (resources is not null)
            {
                var admission = resources.TryAdmit(model, placement.Endpoint, placement.Workload, ResourceWork.Execute);
                if (admission.Reservation is null)
                    return new(admission.Status, admission.Reason, MemoryWait: admission.MemoryWait);
                reservation = admission.Reservation;
            }
            var adapter = adapters[model.EndpointId];
            MarkActive(model, true);
            return new(AdmissionStatus.Admitted, null,
                (context, cancellation) => ExecuteReservedAsync(payload, model, adapter, reservation, context, cancellation), model.PlacementEpoch);
        }
        finally { operation.Release(); }
    }

    private async Task<ExecutionResult> ExecuteReservedAsync(InferenceRequest payload, Deployment model, ProviderAdapter adapter,
        ResourceReservation? reservation, HttpContext context, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation,
            reservation?.Cancellation ?? CancellationToken.None);
        ProviderExecution? execution = null;
        ProviderFailure? failure = null;
        bool settled;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            execution = await payload.ForwardAsync(model, adapter, context, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref lastExecution, execution);
        }
        catch (ProviderFailure error)
        {
            if (error.Status is >= 500 or 409 || error.AllocationFailure)
                SignalRefresh(model.EndpointId);
            if (error.AllocationFailure && reservation is not null)
                await resources!.AllocationFailedAsync(reservation);
            failure = error.Status == 429 ? new(503, error.Message) : error;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or HttpRequestException)
        {
            SignalRefresh(model.EndpointId);
            failure = error is OperationCanceledException ? new(503, "Inference was cancelled.") :
                new(502, "The provider connection failed during inference.");
        }
        finally
        {
            settled = await FinishExecutionAsync(model, adapter, reservation, !payload.Submitted || payload.Settled);
        }
        var retry = settled && !context.Response.HasStarted &&
            (!payload.Submitted && failure?.Code == "generic_instance_retired" || payload.RejectedBeforeInference);
        if (retry)
        {
            // Release the reservation before replacing inventory. Inference was
            // either never submitted or explicitly rejected before acceptance.
            // The queue retains its original deadline.
            try { await RefreshAsync(model.EndpointId, cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        return new(settled, failure, execution, RetryBeforeSubmission: retry);
    }

    internal async Task<BenchmarkResult> BenchmarkAsync(string id, Workload workload, string pass, string runtime,
        CancellationToken cancellation, BenchmarkProtocol.ChatCalibration? calibration = null)
    {
        Deployment model;
        ProviderAdapter adapter;
        ResourceReservation reservation;
        await operation.WaitAsync(cancellation);
        try
        {
            model = Find(id);
            var endpoint = View.Endpoints.First(item => item.Id == model.EndpointId);
            if (ExclusiveBlocker(View, endpoint) is { } blocker)
                throw new ProviderFailure(409, blocker);
            if (!model.Eligible || model.Instance?.ResourceFingerprint != runtime || model.Busy ||
                model.Instance?.Busy == true || uncertainModels.ContainsKey(id))
                throw new ProviderFailure(409, "The benchmark deployment is not settled and ready.");
            var snapshot = View;
            if (NeedsModeSwitch(snapshot, model) || OtherModeHasWork(snapshot, model))
                await PrepareResidencyAsync(model, null, cancellation);
            adapter = adapters[model.EndpointId];
            reservation = resources!.TryAdmit(model, endpoint,
                workload, ResourceWork.Benchmark, profiling: true, speedSample: pass == BenchmarkProtocol.SpeedPass).Require();
            MarkActive(model, true);
        }
        finally { ReleaseOperation(); }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, reservation.Cancellation);
        var submitted = false;
        var settled = false;
        var log = BeginBenchmarkLog?.Invoke(id, workload, pass);
        try
        {
            var result = await BenchmarkProtocol.RunAsync(model, adapter, workload, pass, () =>
            {
                submitted = true;
                settled = false;
            }, () => settled = true, linked.Token, calibration);
            log?.Invoke(result, null, null);
            return result;
        }
        catch (ProviderFailure error)
        {
            log?.Invoke(null, error.Status, error.Message);
            if (error.AllocationFailure)
                await resources!.AllocationFailedAsync(reservation);
            throw;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            log?.Invoke(null, null, "Benchmark was interrupted.");
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke(null, 502, error is UnauthorizedAccessException
                ? "The operating system denied access during the benchmark."
                : "Mango could not exchange benchmark data with the provider.");
            throw;
        }
        finally
        {
            await FinishExecutionAsync(model, adapter, reservation, !submitted || settled);
        }
    }

    private async Task<bool> FinishExecutionAsync(Deployment model, ProviderAdapter adapter, ResourceReservation? reservation,
        bool settled)
    {
        settled = settled || await ObserveIdleAsync(adapter, model.Model, wait: true, CancellationToken.None);
        await operation.WaitAsync(CancellationToken.None);
        try
        {
            MarkActive(model, false);
            if (adapter is StrataAdapter strata)
                strata.Touch();
            reservation?.Complete(settled);
            if (settled)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                try
                {
                    await RefreshCachedOccupancyAsync(View.Models.Where(item => item.Id == model.Id), timeout.Token);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { SignalRefresh(model.EndpointId); }
            }
            else
            {
                uncertainModels[model.Id] = model.EndpointId;
                Publish();
                SignalRefresh(model.EndpointId);
            }
        }
        finally { ReleaseOperation(); }
        return settled;
    }

    private void ReleaseOperation()
    {
        operation.Release();
        AdmissionChanged?.Invoke();
    }

    private async Task EnterConfigurationAsync(bool automatic, CancellationToken cancellation)
    {
        if (!automatic)
            await operation.WaitAsync(cancellation);
        else if (!await operation.WaitAsync(0, cancellation))
            throw new ProviderFailure(423, "Waiting for the current provider operation to finish.");
    }

    private bool WorkInProgress(Guid endpoint, bool includeUncertain = true) =>
        activeModels.Values.Any(item => item.Endpoint == endpoint) ||
        includeUncertain && startupWork.ContainsKey(endpoint) ||
        (includeUncertain ? resources?.HasWork(endpoint) : resources?.HasRunning(endpoint)) == true;

    private void MarkActive(Deployment model, bool active)
    {
        var count = activeModels.GetValueOrDefault(model.Id).Count + (active ? 1 : -1);
        if (count > 0)
            activeModels[model.Id] = (model.EndpointId, count);
        else
            activeModels.TryRemove(model.Id, out _);
    }

    internal async Task<ReleaseResult> ReleaseManagedAsync(CancellationToken cancellation, bool includeYolo = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(View.Endpoints.Any(endpoint => endpoint.HostReserved) ? StrataAdapter.ReleaseTimeout : TimeSpan.FromSeconds(25));
        var released = new List<ReleasedEndpoint>();
        try
        {
            var interrupted = new Dictionary<Guid, int?>();
            if (includeYolo)
            {
                // Activity withdrawal cancels the requests and the owned runtimes independently.
                // A stream that has not unwound must not keep the engines resident.
                foreach (var (id, adapter) in adapters)
                {
                    if (adapter is StrataAdapter strata)
                        strata.Interrupt();
                    else if (adapter is BasaltAdapter basalt)
                    {
                        interrupted[id] = basalt.OwnedProcessId;
                        basalt.Interrupt();
                    }
                }
            }
            while (activeModels.Keys.Any(id => includeYolo || !IsYolo(id)) ||
                View.Endpoints.Any(item => resources?.HasRunning(item.Id, includeYolo) == true))
                await Task.Delay(100, deadline.Token);
            await operation.WaitAsync(deadline.Token);
            try
            {
                foreach (var endpoint in View.Endpoints.Where(item => item.Mode == ProviderMode.Managed).ToArray())
                {
                    var adapter = adapters[endpoint.Id];
                    if (adapter is StrataAdapter strata)
                    {
                        if (strata.Reserved)
                        {
                            await ReleaseStrataAsync(endpoint.Id, strata, deadline.Token);
                            released.Add(new(endpoint.Id, null));
                        }
                        continue;
                    }
                    if (adapter is BasaltAdapter basalt && includeYolo)
                    {
                        var pid = basalt.OwnedProcessId ?? interrupted.GetValueOrDefault(endpoint.Id);
                        await basalt.StopAsync(deadline.Token);
                        SettleReleased(endpoint.Id);
                        await RefreshOneAsync(endpoint.Id, deadline.Token);
                        if (pid.HasValue)
                            released.Add(new(endpoint.Id, pid));
                        continue;
                    }
                    var ownedPid = adapter.OwnedProcessId;
                    var owned = ownedPid.HasValue && (includeYolo || !View.Models.Any(model => model.EndpointId == endpoint.Id && model.Yolo));
                    if (!owned)
                        await RefreshOneAsync(endpoint.Id, deadline.Token);
                    if (!owned && startupWork.ContainsKey(endpoint.Id))
                        return new(released.ToArray(), StartupWorkWait);
                    while (!owned && uncertainModels.Any(item => item.Value == endpoint.Id && (includeYolo || !IsYolo(item.Key)) &&
                        uncertainLoads.ContainsKey(item.Key) &&
                        !View.Models.Any(model => model.Id == item.Key && model.Instance is not null)))
                    {
                        // An absent instance cannot prove that a canceled provider load stopped.
                        await Task.Delay(250, deadline.Token);
                        await RefreshOneAsync(endpoint.Id, deadline.Token);
                    }
                    var models = View.Models.Where(item => item.EndpointId == endpoint.Id && item.Instance is not null &&
                        item.Model.Origin != ModelOrigin.LmLink && (includeYolo || !item.Yolo)).ToArray();
                    var uncertain = uncertainModels.Any(item => item.Value == endpoint.Id && (includeYolo || !IsYolo(item.Key)));
                    if (!owned && !View.Endpoints.Any(item => item.Id == endpoint.Id && item.Online))
                    {
                        if (models.Length == 0 && !uncertain && adapter is LlamaAdapter llama &&
                            (resources?.Observation?.Workers.GetValueOrDefault(endpoint.Id)?.Processes
                                .All(pid => !WindowsObservation.ProcessExists(pid)) ?? true) &&
                            await llama.IsLaunchPortFreeAsync(deadline.Token))
                            continue;
                        return new(released.ToArray(), $"Mango could not verify release because the {endpoint.Profile} provider was unreachable.");
                    }
                    if (models.Length == 0 && !owned && !uncertain)
                        continue;
                    using var unload = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    unload.CancelAfter(TimeSpan.FromSeconds(6));
                    try
                    {
                        foreach (var model in models)
                            await adapter.UnloadAsync(model.Model, unload.Token);
                    }
                    catch (Exception error) when (error is ProviderFailure or OperationCanceledException or System.ComponentModel.Win32Exception)
                    {
                        // An unload may complete after its short response deadline. Verify with
                        // the remaining release deadline below; never infer release from an error.
                    }
                    if (owned)
                        await adapter.StopAsync(deadline.Token);
                    await RefreshOneAsync(endpoint.Id, deadline.Token, settleOwnedExit: !owned);
                    var refreshed = View;
                    if (!owned && models.Length != 0 && refreshed.Endpoints.Any(item => item.Id == endpoint.Id && item.Online) &&
                        !refreshed.Models.Any(item => item.EndpointId == endpoint.Id && item.Instance is not null &&
                            item.Model.Origin != ModelOrigin.LmLink && (includeYolo || !item.Yolo)))
                        ConfirmReleased(endpoint.Id, includeYolo);
                    if ((!owned && !refreshed.Endpoints.Any(item => item.Id == endpoint.Id && item.Online)) ||
                        refreshed.Models.Any(item => item.EndpointId == endpoint.Id && item.Instance is not null && item.Model.Origin != ModelOrigin.LmLink && (includeYolo || !item.Yolo)) ||
                        !owned && uncertainModels.Any(item => item.Value == endpoint.Id && (includeYolo || !IsYolo(item.Key))))
                        return new(released.ToArray(), $"Mango could not verify release after requesting unload from the {endpoint.Profile} provider.");
                    released.Add(new(endpoint.Id, owned ? ownedPid : null));
                }
                var remaining = uncertainModels.Where(item => includeYolo || !IsYolo(item.Key)).Select(item => item.Value)
                    .Distinct().Except(released.Select(item => item.Id)).ToArray();
                foreach (var endpoint in remaining)
                    await RefreshOneAsync(endpoint, deadline.Token);
                if (uncertainModels.Where(item => includeYolo || !IsYolo(item.Key)).Select(item => item.Value).Except(released.Select(item => item.Id)).Any())
                    return new(released.ToArray(), "An attached provider has not confirmed that its request stopped.");
                if (!startupWork.IsEmpty)
                    return new(released.ToArray(), StartupWorkWait);
                return new(released.ToArray());
            }
            finally { ReleaseOperation(); }
        }
        catch (Exception error) when (error is ProviderFailure or IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            return new(released.ToArray(), ReleaseDeadline);
        }
    }

    public void RequestSettlementRefresh(string deployment)
    {
        if (uncertainModels.TryGetValue(deployment, out var endpoint))
            SignalRefresh(endpoint);
    }

    private void SignalRefresh(Guid id)
    {
        if (!pendingRefreshes.TryAdd(id, 0))
            return;
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task<bool> WaitForWakeAsync(SemaphoreSlim signal, TimeSpan delay, CancellationToken stopping)
    {
        if (time is null)
            return await signal.WaitAsync(delay, stopping);
        using var timeout = new CancellationTokenSource(delay, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token);
        try { await signal.WaitAsync(wait.Token); return true; }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { return false; }
    }

    private TimeSpan RetryRemaining(ReachabilityRetry retry) => retry.Delay - clock.GetElapsedTime(retry.CheckedAt);

    private async Task RunReachabilityAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var retries = reachabilityRetries.ToArray();
                if (retries.Length == 0)
                {
                    await reachabilityWake.WaitAsync(stopping);
                    continue;
                }
                var (id, retry) = retries.MinBy(item => RetryRemaining(item.Value));
                var wait = RetryRemaining(retry);
                if (wait > TimeSpan.Zero)
                {
                    await WaitForWakeAsync(reachabilityWake, wait, stopping);
                    continue;
                }
                await operation.WaitAsync(stopping);
                try
                {
                    if (reachabilityRetries.GetValueOrDefault(id) != retry)
                        continue;
                    reachabilityRetries[id] = retry with
                    {
                        CheckedAt = clock.GetTimestamp(),
                        Delay = TimeSpan.FromSeconds(Math.Min(retry.Delay.TotalSeconds * 2, 60))
                    };
                    if (!await AcceptsConnectionAsync(retry.Address, stopping))
                        continue;
                    // Only a reachable socket can trigger inventory, through the normal authenticated adapter.
                    pendingRefreshes.TryRemove(id, out _);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    timeout.CancelAfter(ProviderLimits.ControlTimeout);
                    try { await RefreshOneAsync(id, timeout.Token); }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                    {
                        reachabilityRetries.TryRemove(id, out _);
                    }
                }
                finally { ReleaseOperation(); }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private static async Task<bool> AcceptsConnectionAsync(Uri origin, CancellationToken stopping)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        // Resolve localhost explicitly so a readiness check can never contact a non-loopback address.
        IPAddress[] addresses = IPAddress.TryParse(origin.DnsSafeHost, out var address) ? [address]
            : Socket.OSSupportsIPv6 ? [IPAddress.IPv6Loopback, IPAddress.Loopback] : [IPAddress.Loopback];
        try { await socket.ConnectAsync(addresses, origin.Port, timeout.Token); return true; }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { return false; }
    }

    private void RecordReachabilityFailure(Guid id, ProviderFailure error)
    {
        var endpoint = store.Value.Endpoints.Single(endpoint => endpoint.Id == id);
        var address = new Uri(endpoint.Address);
        // On-demand owned runtimes can be intentionally stopped until the next authorized load.
        if (!error.ConnectionRefused || !address.IsLoopback || endpoint.Executable is not null ||
            endpoint.Profile == ProviderProfile.Strata)
        {
            reachabilityRetries.TryRemove(id, out _);
            return;
        }
        if (reachabilityRetries.TryAdd(id, new(address, clock.GetTimestamp(), TimeSpan.FromSeconds(5))))
        {
            try { reachabilityWake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    private async Task RefreshOneAsync(Guid id, CancellationToken cancellation, bool settleOwnedExit = true, bool startupScan = false)
    {
        var started = clock.GetTimestamp();
        var inspected = false;
        try
        {
            var adapter = adapters[id];
            var result = await adapter.InspectAsync(cancellation);
            await RememberContextsAsync(id, result, cancellation);
            reachabilityRetries.TryRemove(id, out _);
            observations[id] = new(result, null, DateTimeOffset.UtcNow);
            if (startupScan || startupWork.ContainsKey(id))
                await CheckStartupInventoryAsync(id, adapter, result, startupScan, cancellation);
            if (adapter is StrataAdapter { Reserved: false })
                SettleReleased(id);
            if (adapter is LlamaAdapter { HasInventoryEvents: true } llama && !watchers.ContainsKey(id))
            {
                var stop = new CancellationTokenSource();
                watchers[id] = (stop, llama.WatchInventoryAsync(() => SignalRefresh(id), stop.Token));
            }
            foreach (var key in uncertainModels.Where(pair => pair.Value == id).Select(pair => pair.Key).ToArray())
            {
                var model = result.Models.FirstOrDefault(model => model.Id == key);
                var load = uncertainLoads.GetValueOrDefault(key);
                bool settled;
                if (model is { Instances.Length: > 0 })
                {
                    if (load is not null) load.FirstEmptyAt = null;
                    // A second idle probe could see the instance disappear and mistake absence for idle.
                    settled = load is not null && adapter is LmStudioAdapter { Generic: true }
                        ? model.Instances.All(instance => instance.ConfirmedIdle)
                        : await ObserveIdleAsync(adapter, model, wait: false, cancellation);
                }
                else if (load?.LiveGenericSince is not null)
                {
                    // The operation gate serializes inspection after LoadAsync unwinds, but the
                    // server may still receive the canceled POST after the first empty snapshot.
                    if (!result.LoadsSettled) load.FirstEmptyAt = null;
                    else load.FirstEmptyAt ??= clock.GetTimestamp();
                    settled = load.FirstEmptyAt is { } first &&
                        clock.GetElapsedTime(first, started) >= ProviderLimits.RefreshCoalesceInterval;
                }
                else
                    settled = load is null || result.LoadsSettled;
                if (settled)
                {
                    uncertainModels.TryRemove(key, out _);
                    uncertainLoads.TryRemove(key, out _);
                    resources?.ConfirmSettled(key);
                }
            }
            inspected = true;
        }
        catch (ProviderFailure error)
        {
            RecordReachabilityFailure(id, error);
            var previous = observations.GetValueOrDefault(id)?.Inventory;
            var adapter = adapters[id];
            var fallback = adapter is LlamaAdapter { ConfiguredModel: { } configured }
                ? new ProviderInventory(previous?.Version,
                    [previous?.Models.FirstOrDefault(model => model.Id == configured.Id) is { } last
                        ? last with { Instances = [], Installed = configured.Installed } : configured], true, adapter.OwnedProcessId.HasValue,
                    adapter.OwnedProcessId.HasValue, adapter.OwnedProcessId)
                : previous ?? new ProviderInventory(null, [], false, false, false);
            observations[id] = new(fallback, error.Message, DateTimeOffset.UtcNow, error.AllocationFailure,
                error.Status is 401 or 403, error.ConnectionRefused);
            if (adapter is not StrataAdapter && settleOwnedExit && fallback.CanLoad && !adapter.OwnedProcessId.HasValue && previous?.CanStop == true &&
                (resources?.Observation?.Workers.GetValueOrDefault(id)?.Processes.All(pid => !WindowsObservation.ProcessExists(pid)) ?? true))
                foreach (var key in uncertainModels.Where(pair => pair.Value == id).Select(pair => pair.Key).ToArray())
                {
                    uncertainModels.TryRemove(key, out _);
                    uncertainLoads.TryRemove(key, out _);
                    resources?.ConfirmSettled(key);
                }
        }
        finally
        {
            foreach (var (key, load) in uncertainLoads)
            {
                if (load.LiveGenericSince is not { } since || uncertainModels.GetValueOrDefault(key) != id)
                    continue;
                if (!inspected) load.FirstEmptyAt = null;
                // Retry transient failures briefly without polling unsupported providers forever.
                // Waiting demand also wakes the blocking endpoint, even after this initial window.
                if (load.FirstEmptyAt.HasValue || clock.GetElapsedTime(since) < ProviderLimits.ControlTimeout)
                    SignalRefresh(id);
            }
        }
        Publish();
    }

    private Task ForgetContextAsync(string id, CancellationToken cancellation) => capacities.UpdateAsync(current =>
    {
        if (!current.ContainsKey(id)) return current;
        var next = new Dictionary<string, ServedCapacity>(current);
        next.Remove(id);
        return next;
    }, cancellation);

    // Separate from resource qualification: actual provider limits survive idle unloads.
    private string ContextIdentity(ProviderEndpoint endpoint, ProviderModel model, ModelOptions options, string? version) =>
        ProviderIdentity.Hash(ConfigurationRevision(endpoint), FileStamp(endpoint.Executable), FileStamp(endpoint.ModelFile),
            FileStamp(model.LocalLoadPath), model.Id, model.NativeId, model.ManagementId, version, model.Variant, model.Format,
            model.ArtifactBytes?.ToString(), model.TheoreticalContext?.ToString(), model.PreparedConfiguration,
            model.PreparedContext?.ToString(), options.ServedContext?.ToString(), options.Yolo.ToString(),
            string.Join(',', model.Inputs.Order()), string.Join(',', model.Operations.Order()));

    private async Task RememberContextsAsync(Guid id, ProviderInventory inventory, CancellationToken cancellation)
    {
        var endpoint = store.Value.Endpoints.Single(endpoint => endpoint.Id == id);
        var updated = new Dictionary<string, ServedCapacity>(capacities.Value);
        foreach (var model in inventory.Models)
        {
            var options = store.Value.Models.GetValueOrDefault(model.Id) ?? new ModelOptions(null, [], null, null, null, null, 0);
            var identity = ContextIdentity(endpoint, model, options, inventory.Version);
            if (updated.GetValueOrDefault(model.Id)?.Identity != identity) updated.Remove(model.Id);
            if (model.Instances.Length == 0) continue;
            // Unknown on a new load invalidates the previous measurement. Never borrow another instance's capacity.
            if (model.AmbiguousInstance || model.Instances.Any(instance => instance.Context is not (> 0 and <= ProviderLimits.MaxContext)))
                updated.Remove(model.Id);
            else
                updated[model.Id] = new(identity, model.Instances.Min(instance => instance.Context!.Value),
                    model.Instances.Select(instance => instance.ResourceFingerprint).Distinct().Order().ToArray());
        }
        if (updated.Count != capacities.Value.Count || updated.Any(pair => !capacities.Value.TryGetValue(pair.Key, out var old) ||
                old.Identity != pair.Value.Identity || old.Context != pair.Value.Context ||
                !old.LoadConfigurations.SequenceEqual(pair.Value.LoadConfigurations)))
            await capacities.UpdateAsync(_ => updated, cancellation);
    }

    private void Publish()
    {
        var value = store.Value;
        var previous = Volatile.Read(ref view);
        var endpoints = new List<EndpointStatus>();
        var models = new List<Deployment>();
        foreach (var endpoint in value.Endpoints)
        {
            var observation = observations.GetValueOrDefault(endpoint.Id);
            var inventory = observation?.Inventory;
            var online = observation is { Error: null };
            var adapter = adapters.GetValueOrDefault(endpoint.Id);
            var strata = adapter as StrataAdapter;
            var loading = exclusiveLoad is { } load && load.Endpoint == endpoint.Id ? load.Started : (DateTimeOffset?)null;
            endpoints.Add(new(endpoint.Id, endpoint.Profile, endpoint.Mode, endpoint.Address,
                endpoint.ProtectedToken is not null ? endpoint.Id : null, endpoint.Executable, endpoint.ModelFile,
                online, inventory?.Version, observation?.Error, observation?.ObservedAt,
                inventory?.CanLoad == true && (online || endpoint.Executable is not null),
                inventory?.CanUnload == true && (online || inventory.CanStop),
                strata is not null ? strata.Reserved || loading.HasValue : inventory?.CanStop == true,
                adapter?.OwnedProcessId ?? inventory?.OwnedProcessId,
                inventory?.MaxLoadedModels, observation?.CredentialNeeded == true, ConfigurationRevision(endpoint),
                endpoint.StrataControl, endpoint.StrataModels, strata?.Reserved == true, loading));
            foreach (var model in inventory?.Models ?? [])
            {
                var options = value.Models.GetValueOrDefault(model.Id) ?? new ModelOptions(null, [], null, null, null, null, 0);
                if (options.AliasExplicit is null && IsLegacyDefaultAlias(model, options.Alias))
                    options = options with { Alias = null };
                var configuration = ProviderIdentity.Hash(endpoint.Profile.ToString(), endpoint.Mode.ToString(), endpoint.Address,
                    FileStamp(endpoint.Executable), FileStamp(endpoint.ModelFile), options.ServedContext?.ToString(),
                    options.EmbeddingDimensions?.ToString(), options.MediaTokensPerItem?.ToString());
                if (model.ReportedMediaTokensPerItem is { } mediaBound)
                    configuration = ProviderIdentity.Hash(configuration, "reported-media", mediaBound.ToString());
                if (model.PreparedConfiguration is { } prepared)
                    configuration = ProviderIdentity.Hash(configuration, prepared);
                var old = previous.Models.FirstOrDefault(item => item.Id == model.Id);
                var instance = model.Instances.FirstOrDefault(item => !item.AtCapacity) ?? model.Instances.FirstOrDefault();
                var epoch = !online || instance is null || uncertainModels.ContainsKey(model.Id) ? null :
                    old?.Instance is { } prior && old.PlacementEpoch is { } existing && old.Configuration == configuration &&
                    old.Options.Revision == options.Revision && old.Version == inventory?.Version && prior.Fingerprint == instance.Fingerprint &&
                    prior.NativeGeneration == instance.NativeGeneration && prior.Id == instance.Id &&
                    previous.Endpoints.First(item => item.Id == endpoint.Id).OwnedProcessId == endpoints[^1].OwnedProcessId
                        ? existing : Guid.NewGuid().ToString("N");
                models.Add(new(endpoint.Id, model, options, online, uncertainModels.ContainsKey(model.Id), inventory?.Version,
                    configuration, epoch, capacities.Value.GetValueOrDefault(model.Id) is { } saved &&
                        saved.Identity == ContextIdentity(endpoint, model, options, inventory?.Version) ? saved.Context : null));
            }
        }
        var next = new CatalogView(endpoints.ToArray(), models.ToArray(), value.Selected, store.RecoveryWarning);
        if (!startupWork.IsEmpty)
            next = next with { Models = next.Models.Select(model => !model.Busy && StartupBlocker(model, next, load: false) is not null
                ? model with { AdmissionBlocked = true, PlacementEpoch = null } : model).ToArray() };
        Volatile.Write(ref view, next);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in watchers.Keys.ToArray())
            await StopWatchAsync(id);
        using var timeout = new CancellationTokenSource(View.Endpoints.Any(endpoint => endpoint.HostReserved)
            ? StrataAdapter.ReleaseTimeout : TimeSpan.FromSeconds(10));
        foreach (var adapter in adapters.Values.Where(OwnsRuntime))
        {
            try { await adapter.StopAsync(timeout.Token); }
            catch (Exception error) when (error is OperationCanceledException or System.ComponentModel.Win32Exception or ProviderFailure)
            {
                Console.Error.WriteLine("Mango could not confirm shutdown of an owned provider process.");
            }
        }
        http.Dispose();
        operation.Dispose();
        input.Dispose();
        wake.Dispose();
        reachabilityWake.Dispose();
    }

    private async Task StopWatchAsync(Guid id)
    {
        if (!watchers.Remove(id, out var watcher))
            return;
        using var stop = watcher.Stop;
        await stop.CancelAsync();
        try { await watcher.Work; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task<bool> ObserveIdleAsync(ProviderAdapter adapter, ProviderModel model, bool wait,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            do
            {
                var idle = await adapter.CheckIdleAsync(model, timeout.Token);
                if (idle != false || !wait)
                    return idle == true;
                await Task.Delay(200, timeout.Token);
            } while (true);
        }
        catch (Exception error) when (error is ProviderFailure or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private ProviderAdapter CreateAdapter(ProviderEndpoint endpoint) => endpoint.Profile switch
    {
        ProviderProfile.LmStudio or ProviderProfile.Generic => new LmStudioAdapter(http, endpoint),
        ProviderProfile.UnslothStudio or ProviderProfile.UnslothRun => new UnslothAdapter(http, endpoint),
        ProviderProfile.Strata => new StrataAdapter(http, endpoint, directory, () => { Publish(); SignalRefresh(endpoint.Id); }),
        ProviderProfile.Basalt => new BasaltAdapter(http, endpoint, () => { Publish(); SignalRefresh(endpoint.Id); }),
        _ => new LlamaAdapter(http, endpoint)
    };

    private Deployment Find(string id) => View.Models.FirstOrDefault(item => item.Id == id)
        ?? throw new ProviderFailure(404, "The deployment was not found in the local inventory.");

    internal static bool IsLegacyDefaultAlias(ProviderModel model, string? alias)
    {
        if (alias is null)
            return false;
        var basename = model.NativeId.Contains('\\') || Path.IsPathRooted(model.NativeId)
            ? Path.GetFileNameWithoutExtension(model.NativeId) : model.NativeId;
        return ValidAlias(basename) ? string.Equals(alias, basename, StringComparison.Ordinal)
            : string.Equals(alias, $"model-{model.Id[..12].ToLowerInvariant()}", StringComparison.Ordinal);
    }

    internal static string DefaultAddress(ProviderProfile profile) => profile switch
    {
        ProviderProfile.Generic => throw new ProviderFailure(400, "Enter the generic provider's origin."),
        ProviderProfile.LmStudio => "http://127.0.0.1:1234",
        ProviderProfile.UnslothStudio or ProviderProfile.UnslothRun => "http://127.0.0.1:8888",
        ProviderProfile.Strata => "http://127.0.0.1:18765",
        ProviderProfile.Basalt => "http://127.0.0.1:18766",
        _ => "http://127.0.0.1:8080"
    };

    internal static string NormalizeAddress(string address)
    {
        if (address.Length > 2048 || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.Port is <= 0 or > 65535 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath != "/" ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new ProviderFailure(400, "Use a loopback HTTP or HTTPS provider origin without credentials, paths, or query parameters.");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static void ValidateEndpoint(ProviderEndpoint endpoint)
    {
        _ = NormalizeAddress(endpoint.Address);
        if (endpoint.Id == Guid.Empty || !Enum.IsDefined(endpoint.Profile) || !Enum.IsDefined(endpoint.Mode))
            throw new ProviderFailure(400, "The provider registration is invalid.");
        if (endpoint.Profile == ProviderProfile.Strata)
        {
            if (!OperatingSystem.IsWindows())
                throw new ProviderFailure(400, "Mango's managed Strata runtime requires Windows.");
            var local = new Uri(endpoint.Address);
            if (endpoint.Mode != ProviderMode.Managed || local.Scheme != "http" || local.Host != "127.0.0.1" ||
                endpoint.ProtectedToken is not null || endpoint.Executable is not null || endpoint.ModelFile is not null ||
                endpoint.StrataControl is { } control && !LocalPath(control) ||
                endpoint.StrataModels is { } models && !LocalPath(models))
                throw new ProviderFailure(400, "Managed Strata needs an IPv4 loopback HTTP address and any folder overrides must be absolute local paths.");
            return;
        }
        if (endpoint.StrataControl is not null || endpoint.StrataModels is not null)
            throw new ProviderFailure(400, "Strata folders apply only to a Strata registration.");
        if (endpoint.Profile == ProviderProfile.Basalt)
        {
            var local = new Uri(endpoint.Address);
            if (!OperatingSystem.IsWindows() || endpoint.Mode != ProviderMode.Managed || local.Scheme != "http" || local.Host != "127.0.0.1" ||
                endpoint.ProtectedToken is not null || !LocalPath(endpoint.Executable) || !LocalPath(endpoint.ModelFile) ||
                !string.Equals(Path.GetFileName(endpoint.Executable), "basalt.exe", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(endpoint.ModelFile), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ProviderFailure(400, "Managed Basalt needs an IPv4 loopback HTTP address and absolute local basalt.exe and JSON configuration paths.");
            return;
        }
        if (endpoint.Executable is null && endpoint.ModelFile is null)
            return;
        var uri = new Uri(endpoint.Address);
        if (endpoint.Mode != ProviderMode.Managed || endpoint.Profile is not (ProviderProfile.LlamaSingle or ProviderProfile.LlamaEmbedding) ||
            uri.Scheme != "http" || uri.Host != "127.0.0.1" ||
            !LocalPath(endpoint.Executable) || !LocalPath(endpoint.ModelFile) ||
            !string.Equals(Path.GetFileName(endpoint.Executable), OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server",
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(endpoint.ModelFile), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new ProviderFailure(400, "Launching llama-server requires managed single-model mode, IPv4 loopback HTTP, and absolute local executable and GGUF paths.");
    }

    private static bool LocalPath(string? path) => path is { Length: >= 2 and <= 1024 } && !path.Any(char.IsControl) &&
        Path.IsPathFullyQualified(path) && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ||
            path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    private static string? FileStamp(string? path)
    {
        if (path is null)
            return null;
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return path; }
    }

    private static string? Validate(ProviderSettings value)
    {
        try
        {
            if (value.Endpoints is null || value.Models is null || value.Endpoints.Length > ProviderLimits.MaxEndpoints ||
                value.Endpoints.Any(endpoint => endpoint is null) ||
                value.Endpoints.DistinctBy(endpoint => endpoint.Id).Count() != value.Endpoints.Length)
                return "The local provider configuration is invalid.";
            foreach (var endpoint in value.Endpoints)
                ValidateEndpoint(endpoint);
            foreach (var model in value.Models.Values)
                ValidateModel(model);
            return null;
        }
        catch (ProviderFailure error) { return error.Message; }
    }

    internal static void ValidateModel(ModelOptions value)
    {
        if (value is null || value.Alias is not null && !ValidAlias(value.Alias) || value.Ratings is null || value.Ratings.Count > 64 ||
            value.Ratings.Any(rating => string.IsNullOrWhiteSpace(rating.Key) || rating.Key.Length > 100 ||
                rating.Key.Any(char.IsControl) || rating.Value is < 0 or > 5) ||
            value.ServedContext is < 1 or > ProviderLimits.MaxContext ||
            value.EmbeddingDimensions is < 1 or > ProviderLimits.MaxEmbeddingDimensions ||
            value.MediaTokensPerItem is < 1 or > ProviderLimits.MaxContext ||
            value.EmbeddingFamily is { } family && !ValidAlias(family) || value.Revision < 0)
            throw new ProviderFailure(400, "Use a valid model alias, ratings from 0 to 5, and positive model limits.");
    }

    internal static void RequireCompatibleAlias(Deployment model, IEnumerable<Deployment> others)
    {
        if (model.Alias is null)
            return;
        foreach (var other in others.Where(item => !item.ServingDisabled && item.Id != model.Id && SameAlias(item.Alias, model.Alias)))
        {
            if (model.Model.Operations.Contains(InferenceOperation.Embeddings) &&
                other.Model.Operations.Contains(InferenceOperation.Embeddings) &&
                (model.EmbeddingDimensions is { } dimensions && other.EmbeddingDimensions is { } otherDimensions && dimensions != otherDimensions ||
                 !model.Model.EmbeddingEncodings.Intersect(other.Model.EmbeddingEncodings).Any()))
                throw new ProviderFailure(409, "Embeddings under one alias must have compatible dimensions and encodings.");
        }
    }

    internal static bool ValidAlias(string? value) => value is { Length: > 0 and <= 200 } && !SameAlias(value, "best") &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '/' or ':');
    private static bool SameAlias(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string ConfigurationRevision(ProviderEndpoint endpoint) => ProviderIdentity.Hash(
        endpoint.Id.ToString(), endpoint.Profile.ToString(), endpoint.Mode.ToString(), endpoint.Address,
        endpoint.ProtectedToken, endpoint.Executable, endpoint.ModelFile, endpoint.StrataControl, endpoint.StrataModels);
}
