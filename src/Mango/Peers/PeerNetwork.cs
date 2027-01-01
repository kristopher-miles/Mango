using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mango.Host;
using Mango.Logging;
using Mango.Providers;

namespace Mango.Peers;

internal sealed partial class PeerNetwork(string directory, int port, ProviderCatalog providers,
    SnapshotFile<LocalSettings> settings, Func<CancellationToken, Task<TailnetStatus>>? inspectTailnet = null,
    TimeProvider? time = null, MangoRelease? build = null,
    Func<IPAddress[], CancellationToken, Task<WebApplication>>? startListener = null,
    HttpMessageHandler? peerHandler = null, TimeSpan? healthyTransportPollInterval = null) : IAsyncDisposable
{
    private readonly SnapshotFile<PeerDisk> store = new(Path.Combine(directory, "network.json"), PeerValidation.Disk);
    private readonly byte[] credentialContext = SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant()));
    private readonly SemaphoreSlim writer = new(1);
    private readonly SemaphoreSlim transport = new(1);
    private readonly SemaphoreSlim reconciliation = new(1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim transportWake = new(0, 1);
    private readonly CancellationTokenSource stopping = new();
    private static readonly TimeSpan MismatchInterval = TimeSpan.FromSeconds(10);
    private readonly object mismatchLock = new();
    private readonly Dictionary<Guid, Mismatch> mismatches = [];
    private readonly record struct Mismatch(DateTimeOffset EligibleAt, string? Digest);
    private readonly ConcurrentDictionary<Guid, PeerContact> contacts = new();
    private readonly HttpClient http = CreatePeerClient(8, peerHandler);
    private readonly HttpClient inferenceHttp = CreatePeerClient(MaxIngress, peerHandler);
    internal MangoRelease Release { get; } = build ?? MangoRelease.Current;

    private static HttpClient CreatePeerClient(int connections, HttpMessageHandler? handler) => new(handler ?? new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxConnectionsPerServer = connections,
        ConnectTimeout = PeerLimits.CallTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }, disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = PeerLimits.ControlBytes };

    private PeerSnapshot snapshot = new(PeerDisk.Empty, null);
    private TailnetStatus tailnet = TailnetStatus.Waiting;
    private WebApplication? listener;
    private IPAddress[] bound = [];
    private string? listenerError;
    private bool servicePortUnavailable;
    private volatile bool ready;
    private long transportRevision;
    private int reconcileTransport;
    private int refreshCatalog;
    private ReconciliationStatus lastReconciliation = new(null, false);
    private bool needsPeerConfirmation;
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    public PeerSnapshot Snapshot => Volatile.Read(ref snapshot);
    public bool Ready => ready;
    internal int ServicePort => port;
    internal bool ServicePortUnavailable => Volatile.Read(ref servicePortUnavailable);
    public bool IsMember => Snapshot.Self is not null && !DeviceChanged(Snapshot);
    public bool AllowsLocalInference => Snapshot.Self is null || Ready;
    internal bool Draining => serving.Draining;
    internal static JsonSerializerOptions Json => SnapshotFile<PeerDisk>.Json;
    internal RemoteAdmin? Administration { get; private set; }

    internal async Task<bool> DrainForMaintenanceAsync(TimeSpan timeout, CancellationToken cancellation, bool respectDeferral = true)
    {
        if (respectDeferral && settings.Value.MaintenanceDeferred)
            return false;
        Task ingress;
        lock (authorization)
        {
            ingressDrain ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ingressLeases == 0)
                ingressDrain.TrySetResult();
            ingress = ingressDrain.Task;
        }
        var drain = serving.DrainAsync(timeout, cancellation);
        QueueCatalog();
        try { await Task.WhenAll(drain, ingress.WaitAsync(timeout, cancellation)); }
        catch (TimeoutException) { return false; }
        return await drain;
    }

    internal void ResumeAdmissions()
    {
        serving.ResumeAdmissions();
        lock (authorization)
            ingressDrain = null;
        QueueCatalog();
    }

    public object View(HttpRequest request)
    {
        var current = Snapshot;
        var status = Volatile.Read(ref tailnet);
        var localModels = providers.View.Models.ToDictionary(model => model.Id, StringComparer.Ordinal);
        var ratings = new ModelRatings(current, localModels);
        // Settings survive a provider outage. Only a host observation puts a deployment in inventory.
        var observed = current.Records.Catalogs.SelectMany(catalog =>
            catalog.Models.Select(model => (catalog.Node, model.Id))).ToHashSet();
        var inventory = new List<SharedModel>();
        var history = new List<HistoricalModel>();
        foreach (var model in current.Records.Models)
        {
            if (model.Removed || !current.Nodes.TryGetValue(model.Owner, out var owner) || owner.Removed)
                continue;
            var present = model.Owner == current.Self?.Id ? localModels.ContainsKey(model.Deployment)
                : observed.Contains((model.Owner, model.Deployment));
            if (present)
            {
                var alias = CatalogAlias(model, current.Self?.Id, localModels);
                inventory.Add(EffectiveRatings(model, ratings) with { Alias = alias, AliasRatings = ratings.Alias(alias)?.AliasRatings });
            }
            else if (HistoricalModel.From(model, ratings) is { } saved)
                history.Add(saved);
        }
        var reconciliationStatus = Volatile.Read(ref lastReconciliation);
        var members = current.Nodes.Values.Where(node => !node.Removed).OrderBy(node => node.Joined).ThenBy(node => node.Id)
            .Select((node, index) => (Node: node, JoinOrder: index + 1)).ToArray();
        var contact = members.Where(item => item.Node.Id != current.Self?.Id).Select(item =>
        {
            var node = item.Node;
            var last = contacts.GetValueOrDefault(node.Id);
            return new
            {
                node.Id, node.Name, node.Address, node.Joined, item.JoinOrder, last?.LastContact, last?.LastChecked,
                ReachableAtLastCheck = last?.Reachable,
                Release = peerReleases.GetValueOrDefault(node.Id)?.Release,
                Compatible = peerReleases.GetValueOrDefault(node.Id)?.Compatible,
                Current = last is { Reachable: true } && current.MatchesDigest(last.Digest) && !Incompatible(node.Id)
            };
        });
        return new
        {
            Release,
            Identity = current.Records.Identity,
            LocalNode = current.Self is { } self ? new { self.Id, self.Name, self.Address, self.Joined,
                members.Single(member => member.Node.Id == self.Id).JoinOrder } : null,
            Reenroll = current.Records.Identity is not null && (!IsMember || DeviceChanged(current)),
            Ready, Isolated = reconciliationStatus.Isolated, LastReconciled = reconciliationStatus.At,
            Tailnet = new { status.Message, Addresses = bound.Select(address => Tailnet.Origin(address, port)).ToArray(), Error = listenerError },
            RecoveryWarning = store.RecoveryWarning,
            Nodes = contact.ToArray(),
            Keys = current.Records.Keys.Select(KeyView).ToArray(),
            Models = inventory,
            HistoricalModels = history,
            ProviderIntents = current.Records.Providers ?? [],
            Catalogs = current.Records.Catalogs,
            QueueWaitSeconds,
            Unlocked = HasAdmin(current, AdminHeader(request))
        };
    }

    public async Task InitializeAsync()
    {
        Administration = new(this, clock);
        await store.LoadAsync(PeerDisk.Empty);
        needsPeerConfirmation = store.RecoveryWarning is not null;
        if (needsPeerConfirmation && store.Value.Pairings is { Length: > 0 })
            await store.UpdateAsync(disk => disk with { Pairings = null });
        var disk = store.Value;
        string? token = null;
        if (disk.Local?.ProtectedSecret is { } protectedSecret)
        {
            try { token = OpenMembershipSecret(protectedSecret); }
            catch (Exception error) when (error is CryptographicException or FormatException) { }
        }
        Volatile.Write(ref snapshot, new(disk, token));
        await Logs.InitializeAsync(LogConfigurationFor(Snapshot));
        recentRoutingExpiry = clock.CreateTimer(_ => ExpireRoutingMemory(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Logs.Applied += QueueCatalog;
        providers.Changed += QueueCatalog;
        providers.AdmissionChanged += ProviderSettled;
        providers.LifecycleFailed += LogLifecycleFailure;
        providers.BeginBenchmarkLog = BeginBenchmarkLog;
        serving.ActivityChanged += SignalRequests;
        if (providers.Resources is { } protection)
            protection.Changed += ResourceStatusChanged;
        settings.Changed += QueueCatalog;
    }

    public async Task RunAsync(CancellationToken hostStopping, bool refreshTransport = true)
    {
        using var registration = hostStopping.Register(stopping.Cancel);
        var cancellation = stopping.Token;
        using var transportLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task? logs = null;
        Task? transportWorker = null;
        NetworkChange.NetworkAddressChanged += AddressChanged;
        try
        {
            if (refreshTransport)
                await RefreshTransportAsync(cancellation);
            transportWorker = RunTransportAsync(transportLifetime.Token, refreshImmediately: !refreshTransport);
            await ReconcileAsync(cancellation, gate: true);
            for (var retry = 0; !Ready && retry < 3; retry++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 << retry), clock, cancellation);
                await ReconcileAsync(cancellation, gate: true);
            }
            QueueCatalog();
            logs = RunLogDaysAsync(cancellation);
            var daily = NextDaily();
            while (!cancellation.IsCancellationRequested)
            {
                var delay = NextReconciliation(daily) - clock.GetUtcNow();
                if (delay > TimeSpan.Zero)
                    await WaitForWakeAsync(wake, delay, cancellation);
                try
                {
                    if (Interlocked.Exchange(ref reconcileTransport, 0) != 0 || clock.GetUtcNow() >= daily)
                    {
                        await ReconcileAsync(cancellation, gate: !Ready);
                        daily = NextDaily();
                    }
                    await ReconcileMismatchesAsync(cancellation);
                    if (Interlocked.Exchange(ref refreshCatalog, 0) != 0)
                        await PublishCatalogAsync(cancellation);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or PeerFailure)
                {
                    LogOperation("reconciliation", "Mango could not persist or reconcile the latest network change.");
                    listenerError = "Mango could not persist or reconcile the latest network change. Use Refresh to retry.";
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            await transportLifetime.CancelAsync();
            if (transportWorker is not null)
                await transportWorker;
            if (logs is not null)
                await logs;
        }
    }

    private async Task<bool> WaitForWakeAsync(SemaphoreSlim signal, TimeSpan delay, CancellationToken cancellation)
    {
        if (time is null)
            return await signal.WaitAsync(delay, cancellation);
        using var timeout = new CancellationTokenSource(delay, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        try { await signal.WaitAsync(wait.Token); return true; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    private DateTimeOffset NextDaily() => clock.GetUtcNow().AddHours(24).AddMinutes(-Random.Shared.Next(0, 31));

    private void AddressChanged(object? sender, EventArgs args) => QueueTransportRefresh();

    private void QueueTransportRefresh()
    {
        try { transportWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RunTransportAsync(CancellationToken cancellation, bool refreshImmediately)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var interval = bound.Length == 0 || listenerError is not null
                    ? TimeSpan.FromSeconds(3) : healthyTransportPollInterval ?? TimeSpan.FromMinutes(OperatingSystem.IsMacOS() ? 5 : 1);
                var addressEvent = !refreshImmediately && await WaitForWakeAsync(transportWake, interval, cancellation);
                refreshImmediately = false;
                try
                {
                    var changed = await RefreshTransportAsync(cancellation);
                    if (addressEvent || changed)
                    {
                        Volatile.Write(ref reconcileTransport, 1);
                        Wake();
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or PeerFailure)
                {
                    LogOperation("transport", "Mango could not persist the latest Tailscale address.");
                    listenerError = "Mango could not persist the latest Tailscale address. Retrying.";
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void QueueCatalog()
    {
        Volatile.Write(ref refreshCatalog, 1);
        Wake();
    }

    private void ResourceStatusChanged()
    {
        ObserveResourceLog();
        QueueCatalog();
        SignalRequests();
    }

    private void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void QueueMismatch(Guid node, string? digest)
    {
        var current = Snapshot;
        if (!PeerCredentials.IsSecret(digest) || current.MatchesDigest(digest) || current.Self is null ||
            !current.Nodes.TryGetValue(node, out var known) || known.Removed)
            return;
        lock (mismatchLock)
        {
            var previous = mismatches.GetValueOrDefault(node);
            mismatches[node] = previous with { Digest = digest };
            if (previous.Digest is null)
                Wake();
        }
    }

    private DateTimeOffset NextReconciliation(DateTimeOffset daily)
    {
        lock (mismatchLock)
            return mismatches.Values.Where(item => item.Digest is not null).Select(item => item.EligibleAt).Append(daily).Min();
    }

    private async Task ReconcileMismatchesAsync(CancellationToken cancellation)
    {
        Guid[] due;
        lock (mismatchLock)
        {
            var now = clock.GetUtcNow();
            var eligible = mismatches.Where(item => item.Value.EligibleAt <= now).ToArray();
            foreach (var item in eligible.Where(item => item.Value.Digest is null))
                mismatches.Remove(item.Key);
            due = eligible.Where(item => item.Value.Digest is not null).Select(item => item.Key).ToArray();
        }

        foreach (var id in due)
        {
            string? digest;
            lock (mismatchLock)
            {
                digest = mismatches[id].Digest;
                mismatches[id] = new(clock.GetUtcNow() + MismatchInterval, null);
            }
            var current = Snapshot;
            if (!current.MatchesDigest(digest) && !current.MatchesDigest(contacts.GetValueOrDefault(id)?.Digest) &&
                current.Nodes.TryGetValue(id, out var node) && !node.Removed && !Incompatible(id))
                await ReconcileOneAsync(node, cancellation);
        }
    }

    internal async Task<bool> RefreshTransportAsync(CancellationToken cancellation)
    {
        await transport.WaitAsync(cancellation);
        try
        {
            var previous = tailnet;
            var status = await (inspectTailnet ?? Tailnet.ReadAsync)(cancellation);
            // Keep the last verified transport only while every bound address is still on the interface.
            if (status.InterfaceAddressesOnReadFailure is { } stillPresent && bound.Length != 0 &&
                bound.All(stillPresent.Contains))
                return false;
            Volatile.Write(ref tailnet, status);
            var rebind = bound.Length != status.LocalAddresses.Length || !bound.All(status.LocalAddresses.Contains);
            var changed = previous.Device != status.Device || rebind && bound.Length != 0;
            if (changed && Snapshot.Self is not null)
                ready = false;
            if (rebind)
            {
                await StopListenerAsync();
                if (status.LocalAddresses.Length != 0)
                {
                    try
                    {
                        listener = await (startListener is { } start
                            ? start(status.LocalAddresses, cancellation)
                            : PeerRoutes.StartAsync(this, status.LocalAddresses, port, cancellation));
                        bound = status.LocalAddresses;
                        changed = true;
                        listenerError = null;
                        Volatile.Write(ref servicePortUnavailable, false);
                    }
                    catch (Exception error) when (error is IOException || PortBinding.IsUnavailable(error, addressMayChange: true))
                    {
                        listenerError = $"Mango could not bind the Tailscale service port {port}.";
                        Volatile.Write(ref servicePortUnavailable, PortBinding.IsUnavailable(error));
                    }
                }
            }
            if (bound.Length == 0 && status.LocalAddresses.Length == 0)
            {
                listenerError = null;
                Volatile.Write(ref servicePortUnavailable, false);
            }
            if (changed)
            {
                transportRevision++;
                if (Snapshot.Self is not null)
                    ready = false;
            }
            if (await PersistAddressAsync(cancellation))
            {
                transportRevision++;
                ready = false;
                changed = true;
            }
            if (bound.Length != 0)
                listenerError = null;
            return changed;
        }
        finally { transport.Release(); }
    }

    private async Task StopListenerAsync()
    {
        var previous = listener;
        listener = null;
        bound = [];
        if (previous is null)
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await previous.StopAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { await previous.DisposeAsync(); }
    }

    private async Task<(PeerSnapshot Before, PeerSnapshot After)> ChangeAsync(
        Func<PeerSnapshot, PeerDisk> change, CancellationToken cancellation)
    {
        await writer.WaitAsync(cancellation);
        try
        {
            var before = Snapshot;
            var disk = change(before);
            if (ReferenceEquals(disk, before.Disk))
                return (before, before);
            disk = disk with { LastObserved = Math.Max(disk.LastObserved, before.Latest) };
            var token = disk.Local?.ProtectedSecret is not { } encrypted ? null :
                encrypted == before.Local?.ProtectedSecret ? before.Token : OpenMembershipSecret(encrypted);
            await store.UpdateAsync(_ => disk, cancellation);
            var after = new PeerSnapshot(disk, token);
            ConfigureLogs(before, after);
            Volatile.Write(ref snapshot, after);
            AuthorityChanged(before, after);
            if (before.Self?.Id != after.Self?.Id || before.Records.Models != after.Records.Models ||
                before.Records.Providers != after.Records.Providers)
                QueueCatalog();
            if (before.Digest != after.Digest || before.Self?.Id != after.Self?.Id)
                SignalNetwork();
            return (before, after);
        }
        finally { writer.Release(); }
    }

    private static string UnixMembershipPrefix => OperatingSystem.IsLinux() ? "linux:" : "macos:";

    private LocalMembership ProtectMembership(Guid node, string device, string token, Guid? network = null, string? issuer = null) =>
        new(node, device, OperatingSystem.IsWindows() ? WindowsSecrets.Protect(token, credentialContext) : UnixMembershipPrefix + token, network, issuer);

    private string OpenMembershipSecret(string value)
    {
        if (OperatingSystem.IsWindows())
            return WindowsSecrets.Open(value, credentialContext);
        // shortcut: Unix hosts rely on the private state directory; revisit when adopting platform key stores.
        var prefix = UnixMembershipPrefix;
        return value.StartsWith(prefix, StringComparison.Ordinal) && PeerCredentials.IsSecret(value[prefix.Length..])
            ? value[prefix.Length..] : throw new CryptographicException("Invalid local membership credential.");
    }

    private Revision Next(PeerSnapshot current, Guid node) => current.Next(node, clock.GetUtcNow().ToUnixTimeMilliseconds());
    private bool DeviceChanged(PeerSnapshot current) =>
        tailnet.Device is { } device && current.Local is { } local && device != local.Device;

    private PeerNode RequireMember(PeerSnapshot current)
    {
        if (current.Self is not { } self || DeviceChanged(current))
            throw new PeerFailure(409, "Enroll this installation before changing network state.");
        return self;
    }

    private TailnetStatus RequireInterface()
    {
        var current = tailnet;
        if (current.Device is null || bound.Length == 0)
            throw new PeerFailure(409, listenerError ?? current.Message);
        return current;
    }

    private static string RequireName(string? value, string kind)
    {
        var name = value?.Trim();
        return name is { Length: > 0 and <= 120 } && !name.Any(char.IsControl) ? name :
            throw new PeerFailure(400, $"Enter a {kind} name of at most 120 characters.");
    }

    private static string DisplayName(string value)
    {
        if (Path.IsPathRooted(value))
            value = Path.GetFileName(value);
        return value is { Length: > 0 and <= 512 } && !value.Any(char.IsControl) ? value : "Provider deployment";
    }

    private async Task PublishCatalogAsync(CancellationToken cancellation)
    {
        var (endpointReports, modelReports) = await ApplyIntentsAsync(cancellation);
        var view = providers.View;
        var protection = providers.Resources;
        var preferences = settings.Value;
        var resource = protection?.Status;
        var draining = serving.Draining;
        var accepting = !draining && protection is not { ServingAllowed: false };
        var reason = draining ? "Serving paused for Mango maintenance." : resource?.Reason ??
            (!accepting && preferences.Role == LocalRole.Contributor ? "Checking local provider activity at startup." : null);
        var (before, after) = await ChangeAsync(current =>
        {
            if (current.Self is not { } self || DeviceChanged(current))
                return current.Disk;
            var observations = view.Models.OrderBy(model => model.Id, StringComparer.Ordinal)
                .Take(PeerLimits.ModelsPerNode).Select(model =>
                {
                    var (complete, partial) = protection?.BenchmarkCounts(model) ?? (0, 0);
                    return ObserveDeployment(model, view) with
                    {
                        Endpoint = model.EndpointId, EffectiveAlias = model.Alias, EffectiveRatings = model.Options.Ratings,
                        EffectiveServing = ModelServing.Of(model.Options), Intent = modelReports.GetValueOrDefault(model.Id),
                        Busy = model.Busy || model.Instance?.Busy == true, BenchmarksComplete = complete, BenchmarksPartial = partial
                    };
                }).ToArray();
            var existing = current.Records.Catalogs.FirstOrDefault(catalog => catalog.Node == self.Id);
            var endpoints = view.Endpoints.Select(endpoint => new ObservedProvider(endpoint.Id, endpoint.NetworkProfile, endpoint.Address,
                SafeDetail(endpoint.Version, 512), endpoint.ObservedAt, endpoint.ObservedAt is null ? null : endpoint.Online,
                endpointReports.GetValueOrDefault(endpoint.Id))).Concat(endpointReports
                .Where(item => view.Endpoints.All(endpoint => endpoint.Id != item.Key))
                .Select(item => new ObservedProvider(item.Key, null, null, null, null, null, item.Value)))
                .OrderBy(endpoint => endpoint.Id).ToArray();
            var catalog = new NodeCatalog(self.Id, Next(current, self.Id), self.Name, preferences.Role, observations,
                resource?.State, accepting ? schedulingEpoch : null, endpoints, SafeDetail(reason, 300),
                preferences.Role, preferences.BenchmarkPolicy, clock.GetUtcNow(), Release.Version,
                Logs.Available(LogConfigurationFor(current).Epoch) ? Logs.AppliedEpoch?.Generation : null);
            var changed = existing is null || !JsonSerializer.SerializeToUtf8Bytes(catalog with
                { Revision = existing.Revision, ObservedAt = existing.ObservedAt }, Json)
                .AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(existing, Json));
            var existingModels = current.Records.Models.ToDictionary(model => model.Id, StringComparer.Ordinal);
            var created = view.Models.Where(model => !existingModels.ContainsKey(PeerValidation.ModelId(self.Id, model.Id)))
                .Take(PeerLimits.Models - existingModels.Count).Select(model => ToShared(self.Id, model, catalog.Revision)).ToArray();
            var migrated = view.Models.Select(model =>
            {
                if (!existingModels.TryGetValue(PeerValidation.ModelId(self.Id, model.Id), out var prior) || prior.Removed)
                    return null;
                var updated = prior;
                if (prior.ExactName is null && ProviderIdentity.PublicIdentifier(ModelRatings.ExactName(model)))
                    updated = updated with { ExactName = ModelRatings.ExactName(model) };
                if (prior.AliasExplicit != true && RequestedAlias(prior, model) is null)
                    updated = updated with { Alias = model.ProviderIdentifiers.FirstOrDefault(ProviderCatalog.ValidAlias), AliasExplicit = false };
                return updated == prior ? null : updated with { Revision = catalog.Revision,
                    RatingsRevision = prior.RatingsRevision ?? (prior.Ratings.Count > 0 ? prior.Revision : null) };
            }).OfType<SharedModel>().ToArray();
            var providerIntents = current.Records.Providers ?? [];
            var addedEndpoints = view.Endpoints.Where(endpoint => providerIntents.All(item => item.Owner != self.Id || item.Id != endpoint.Id))
                .Take(PeerLimits.Providers - providerIntents.Length).Select(endpoint => new SharedProvider(endpoint.Id, self.Id,
                    catalog.Revision, endpoint.NetworkProfile, endpoint.Address, true)).ToArray();
            if (!changed && created.Length == 0 && migrated.Length == 0 && addedEndpoints.Length == 0)
                return current.Disk;
            var records = current.Records.Merge(NetworkRecords.Empty with
            {
                Identity = current.Records.Identity,
                Catalogs = changed ? [catalog] : [],
                Models = [.. created, .. migrated], Providers = addedEndpoints
            });
            return current.Disk with { Records = records };
        }, cancellation);
        await PushChangesAsync(before, after, cancellation);
    }

    private static string? SafeDetail(string? text, int maximum) => text is { Length: > 0 } && !text.Any(char.IsControl)
        ? text[..Math.Min(text.Length, maximum)] : null;

    private static SharedModel ToShared(Guid node, Deployment deployment, Revision revision) =>
        new(PeerValidation.ModelId(node, deployment.Id), node, deployment.Id, revision,
            deployment.Alias ?? deployment.ProviderIdentifiers.FirstOrDefault(ProviderCatalog.ValidAlias),
            deployment.Options.Ratings, Serving: ModelServing.Of(deployment.Options), AliasExplicit: deployment.Alias is not null,
            ExactName: ProviderIdentity.PublicIdentifier(ModelRatings.ExactName(deployment)) ? ModelRatings.ExactName(deployment) : null);

    public async ValueTask DisposeAsync()
    {
        Administration?.Dispose();
        stopping.Cancel();
        Logs.Applied -= QueueCatalog;
        providers.Changed -= QueueCatalog;
        providers.AdmissionChanged -= ProviderSettled;
        providers.LifecycleFailed -= LogLifecycleFailure;
        providers.BeginBenchmarkLog = null;
        serving.ActivityChanged -= SignalRequests;
        if (providers.Resources is { } protection)
            protection.Changed -= ResourceStatusChanged;
        settings.Changed -= QueueCatalog;
        await StopListenerAsync();
        await serving.DisposeAsync();
        lock (routing)
        {
            recentRoutingExpiry?.Dispose();
            recentRoutingExpiry = null;
        }
        await StopLogCollectionAsync();
        await Logs.DisposeAsync();
        affinity.Dispose();
        inferenceHttp.Dispose();
        http.Dispose();
        stopping.Dispose();
    }

    private sealed record PeerContact(DateTimeOffset? LastContact, bool Reachable, string? Digest, DateTimeOffset? LastChecked = null);
    private sealed record ReconciliationStatus(DateTimeOffset? At, bool Isolated);
}
