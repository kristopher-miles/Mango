using System.ComponentModel;
using Mango.Host;
using Mango.Providers;

namespace Mango.Resources;

internal sealed partial class ResourceProtection : IDisposable
{
    internal const long MiB = 1024 * 1024;
    private static readonly TimeSpan Sustained = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BenchmarkIdle = TimeSpan.FromMinutes(5);
    private const string ExternalActivity = "Sustained external CPU or GPU activity.";
    private readonly object sync = new();
    private readonly SnapshotFile<LocalSettings> settings;
    private readonly SnapshotFile<ResourceData> store;
    private readonly Func<CatalogView, DateTimeOffset, ResourceObservation> sample;
    private readonly Func<(ulong Total, ulong Available)> ram;
    private readonly TimeProvider clock;
    private readonly WindowsObservation? windows;
    private readonly LinuxObservation? linux;
    private readonly MacObservation? mac;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly List<ResourceReservation> reservations = [];
    private readonly HashSet<string> unsafePlacements = new(StringComparer.Ordinal);
    private ResourceStatus status = new(ContributionState.Withdrawing, "Checking local resources.", null);
    private ResourceObservation? observed;
    private long sampleNumber;
    private int settlementSample;
    private bool telemetryWarning;
    private bool startupInspectionPending;
    private ResourceObservation? hardwareObservation;
    private ResourceObservation? CurrentObservation => observed is { } value &&
        clock.GetUtcNow() - value.At <= TimeSpan.FromSeconds(settings.Value.SampleSeconds + 5) ? value : null;
    private TaskCompletionSource nextObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset? highSince;
    private DateTimeOffset? quietSince;
    private DateTimeOffset lastClient;
    private ResourceEvent? lastEvent;
    private bool withdraw;
    private WithdrawalCause withdrawalCause;
    private Task<ReleaseResult>? release;
    private ResourceObservation? beforeRelease;
    private CancellationTokenSource? benchmarkStop;
    private Task? benchmark;
    private BenchmarkPolicy policy;
    private int stopping;
    public event Action? Changed;
    public event Action? CapacityChanged;

    public ResourceProtection(string directory, SnapshotFile<LocalSettings> settings,
        Func<CatalogView, DateTimeOffset, ResourceObservation>? sample = null,
        Func<(ulong Total, ulong Available)>? ram = null, TimeProvider? clock = null)
    {
        this.settings = settings;
        this.clock = clock ?? TimeProvider.System;
        this.ram = ram ?? (OperatingSystem.IsMacOS() ? MacObservation.ReadRam :
            OperatingSystem.IsLinux() ? LinuxObservation.ReadRam : WindowsMemory.Read);
        if (sample is not null)
            this.sample = sample;
        else if (OperatingSystem.IsLinux())
            this.sample = (linux = new()).Sample;
        else if (OperatingSystem.IsMacOS())
            this.sample = (mac = new()).Sample;
        else
            this.sample = (windows = new()).Sample;
        store = new(Path.Combine(directory, "resources.json"), Validate);
    }

    public ResourceStatus Status { get { lock (sync) return status; } }
    public ResourceObservation? Observation { get { lock (sync) return observed; } }
    public ResourceEvent? LastEvent { get { lock (sync) return lastEvent; } }

    public async Task InitializeAsync(bool requireStartupInspection = false)
    {
        await store.LoadAsync(ResourceData.Empty);
        startupInspectionPending = requireStartupInspection;
        lastClient = clock.GetUtcNow();
        unsafePlacements.UnionWith(store.Value.Unsafe);
        policy = settings.Value.BenchmarkPolicy;
        if (settings.Value.Role == LocalRole.Contributor)
            status = new(ContributionState.Contributor, null, null);
        else
            BeginWithdrawal("Local leech mode is enabled.");
        settings.Changed += SettingsChanged;
    }

    internal async Task InspectStartupAsync(ProviderCatalog providers, CancellationToken cancellation)
    {
        await providers.InspectStartupAsync(cancellation);
        await SampleAndApplyAsync(() => providers.ResourceView, cancellation);
        lock (sync)
            startupInspectionPending = false;
        Changed?.Invoke();
    }

    private void SettingsChanged()
    {
        lock (sync)
        {
            if (settings.Value.Role == LocalRole.Leech)
                foreach (var lease in reservations.Where(item => item.Yolo)) RequestCancel(lease.Stop);
            if (settings.Value.Role == LocalRole.Leech && status.State is not (ContributionState.ManualLeech or ContributionState.Fault))
                BeginWithdrawal("Local leech mode is enabled.");
            else if (settings.Value.Role == LocalRole.Contributor && status.State is ContributionState.ManualLeech or ContributionState.Fault)
                SetStatus(new(ContributionState.Contributor, null, null));
            var next = settings.Value.BenchmarkPolicy;
            if (policy != next)
            {
                policy = next;
                SetBenchmarkReady(next == BenchmarkPolicy.Never);
                if (next == BenchmarkPolicy.Never && !runningForcedBenchmark)
                    RequestCancel(benchmarkStop);
            }
        }
        Signal();
    }

    private void Signal()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task ClientArrivedAsync(CancellationToken cancellation)
    {
        Task? interrupt = null;
        lock (sync)
        {
            lastClient = clock.GetUtcNow();
            if (settings.Value.BenchmarkPolicy == BenchmarkPolicy.WhenConvenient && !runningForcedBenchmark)
            {
                RequestCancel(benchmarkStop);
                interrupt = benchmark;
            }
        }
        if (interrupt is not null)
            try { await interrupt.WaitAsync(TimeSpan.FromSeconds(6), cancellation); }
            catch (TimeoutException) { }
    }

    public bool HasWork(Guid endpoint)
    {
        lock (sync)
            return reservations.Any(item => item.Endpoint == endpoint && !item.Settled);
    }

    public bool HasRunning(Guid endpoint, bool includeYolo = true)
    {
        lock (sync)
            return reservations.Any(item => item.Endpoint == endpoint && item.Running && (includeYolo || !item.Yolo));
    }

    public bool IsAvailable(Deployment model, EndpointStatus endpoint, InferenceOperation? requested = null)
    {
        lock (sync)
            return ServingAllowed && model.Model.ServingUnavailable is null && !model.ServingDisabled && !model.Model.AmbiguousInstance && model.Model.Installed &&
                (model.Eligible || endpoint.Mode == ProviderMode.Managed && endpoint.CanLoad && model.Model.SupportsLoad) &&
                Operations(model, endpoint).Any(operation => requested is null || operation == requested);
    }

    public ServingReadiness Readiness(Deployment model, EndpointStatus endpoint, InferenceOperation? requested = null,
        string? exclusiveBlocker = null, bool modeSwitch = false)
    {
        lock (sync)
        {
            var available = IsAvailable(model, endpoint, requested);
            ServingReadiness State(string state, string reason, string? action = null) => new(state, reason, action, available);
            if (model.ServingDisabled) return State("disabled", "Serving is disabled for this model.");
            if (model.Model.ServingUnavailable is { } unavailable) return State("provider", unavailable, "provider");
            if (model.Model.AmbiguousInstance) return State("device", "LM Studio did not report a uniquely addressable instance for this device.");
            if (!model.Online) return State("offline", "The provider is unreachable. Check its address, credential, and process.", "provider");
            if (!model.Model.Installed) return State("installation", "Install this model in its provider, then refresh the inventory.", "provider");
            if (settings.Value.Role != LocalRole.Contributor) return State("contribution", "Turn on contribution for this computer to serve network requests.", "contribution");
            if (startupInspectionPending) return State("protection", "Checking which provider work survived startup.");
            if (modeSwitch && available)
                return State("modeSwitch", ProviderCatalog.ModeSwitchWait, "provider");
            if (exclusiveBlocker is not null) return State("busy", exclusiveBlocker, "provider");
            if (status.State != ContributionState.Contributor) return State("protection", status.Reason ?? "Local protection is holding contribution.", "protection");
            var operations = Operations(model, endpoint).Where(operation => requested is null || requested == operation).ToArray();
            if (operations.Length == 0) return State("protocol", "The provider has not reported a supported inference operation.", "provider");
            if (!model.Eligible && !(endpoint.CanLoad && model.Model.SupportsLoad))
            {
                if (model.Instance is null) return State("load", "Load this model in its provider. This registration has no authorized load action.", "provider");
                return State("protocol", "The provider has not confirmed this model's serving capabilities.", "provider");
            }
            if (BenchmarkOccupiesSlot)
                return State("busy", "The local benchmark is occupying capacity.");
            if (model.AtCapacity || reservations.Any(item => item.Deployment == model.Id && !item.Settled &&
                    (endpoint.ExclusiveHost || item.Work != ResourceWork.Execute || !item.Running || item.Stop.IsCancellationRequested)))
                return State("busy", "This deployment has active or settling work.");
            return model.Instance is null ? State("readyToLoad", "Ready for automatic loading when a matching request arrives.")
                : State("ready", "Ready for matching requests.");
        }
    }

    internal static bool CanUseNativeBenchmark(Deployment model, EndpointStatus endpoint) =>
        endpoint.Mode == ProviderMode.Managed &&
        (endpoint.CanUnload && model.Model.SupportsUnload || endpoint.CanStop || endpoint.Executable is not null);

    public Admission TryAdmit(Deployment model, EndpointStatus endpoint, Workload workload, ResourceWork work,
        bool profiling = false, bool speedSample = false, bool additionalLoad = false, bool providerManagedFit = false)
    {
        lock (sync)
        {
            if (!ServingAllowed || model.ServingDisabled)
                return Refuse(status.Reason ?? "Local serving is paused.");
            if (work == ResourceWork.Load && (endpoint.Mode != ProviderMode.Managed || !endpoint.CanLoad || !model.Model.SupportsLoad))
                return Refuse("The provider does not authorize loading this deployment.");
            if (model.Yolo && work == ResourceWork.Benchmark && (!speedSample || model.Instance is null))
                return Refuse("YOLO benchmarks require a loaded instance.");
            if (!profiling && BenchmarkOccupiesSlot)
                return new(AdmissionStatus.Wait, "Waiting for the local benchmark to settle.", null);
            var pending = reservations.Where(item => !item.Settled).ToArray();
            foreach (var other in pending)
            {
                if (profiling && other.NativeBenchmark && !other.Running && other.Endpoint != endpoint.Id && !endpoint.ExclusiveHost)
                    continue;
                if (!other.Running || other.Stop.IsCancellationRequested || profiling || other.Work != ResourceWork.Execute ||
                    other.Yolo != model.Yolo || endpoint.ExclusiveHost)
                    return new(AdmissionStatus.Wait, "Waiting for active or settling provider work.", null);
            }
            if (work == ResourceWork.Execute && pending.Count(item => item.Deployment == model.Id) >= model.SlotCapacity)
                return new(AdmissionStatus.Wait, "Waiting for active or settling provider work.", null);

            var cost = MemoryCost.Empty;
            if (additionalLoad && !providerManagedFit && !model.Yolo && work == ResourceWork.Load)
            {
                var peak = CheckedLoadCost(model, workload.Operation);
                if (peak is null || !FitsAdditionalLoad(peak))
                    return new(AdmissionStatus.Wait, "Co-residency exceeds measured headroom or lacks comparable evidence.", null, MemoryWait: true);
                cost = peak;
            }
            var lease = new ResourceReservation(this, model.EndpointId, model.Id, work,
                ProviderIdentity.Hash(model.Id, Configuration(model), workload.Operation.ToString()), cost, true,
                sampleNumber, CurrentObservation?.Workers.GetValueOrDefault(model.EndpointId), model.Yolo, profiling);
            reservations.Add(lease);
            return new(AdmissionStatus.Admitted, null, lease);
        }
    }

    private static Admission Refuse(string reason) => new(AdmissionStatus.Unavailable, reason, null);

    internal bool AdditionalLoadFits(Deployment model, InferenceOperation operation)
    {
        lock (sync)
            return CheckedLoadCost(model, operation) is { } peak && FitsAdditionalLoad(peak);
    }

    internal ActivityResources? ActivitySample()
    {
        lock (sync)
        {
            if (CurrentObservation is not { } observation)
                return null;
            var reserve = (long)settings.Value.EffectiveVramReserveMiB * MiB;
            var vram = observation.Devices.Where(device => !device.Integrated).Select(device =>
                new DeviceHeadroom(device.Name, device.TotalBytes, device.UsedBytes,
                    device is { TotalBytes: { } total, UsedBytes: { } used }
                        ? Math.Max(0, total - used - reserve - reservations.Sum(item => Unused(item, observation, device.Id)))
                        : null, device.Id)).ToArray();
            var totalRam = observation.TotalRam > 0 ? observation.TotalRam : (long?)null;
            var usedRam = totalRam.HasValue && observation.FreeRam >= 0
                ? Math.Max(0, totalRam.Value - observation.FreeRam) : (long?)null;
            return new(observation.At, observation.TotalCpu, observation.TotalGpu, usedRam, totalRam, vram);
        }
    }

    internal static bool Covers(Workload limit, Workload actual) =>
        limit.Operation == actual.Operation && limit.Units >= actual.Units;

    private bool FitsAdditionalLoad(MemoryCost cost)
    {
        if (CurrentObservation is not { TotalRam: > 0, Hardware: not null } latest) return false;
        var free = latest.FreeRam;
        try { free = checked((long)ram().Available); }
        catch (Win32Exception) { WarnTelemetry("Mango could not refresh available RAM."); }
        var current = settings.Value;
        if (cost.RamBytes > free - ConfiguredRamReserve(latest, current) - reservations.Sum(item => Unused(item, latest, null)))
            return false;
        var devices = mac is not null ? mac.ReadFreshGpuMemory() : linux is not null ? linux.ReadFreshGpuMemory() : windows?.ReadFreshGpuMemory() ?? latest.Devices;
        if (devices is null || (linux is not null || mac is not null) && !devices.Select(device => device.Id).SequenceEqual(latest.Devices.Select(device => device.Id)))
            return false;
        foreach (var device in devices.Where(device => !device.Integrated))
        {
            if (!cost.DeviceBytes.TryGetValue(device.Id, out var peak) ||
                device is not { TotalBytes: { } total, UsedBytes: { } used } ||
                peak > 0 && peak > total - used - (long)current.EffectiveVramReserveMiB * MiB -
                    reservations.Sum(item => Unused(item, latest, device.Id)))
                return false;
        }
        return cost.DeviceBytes.Keys.All(id => devices.Any(device => device.Id == id && !device.Integrated));
    }

    private static long ConfiguredRamReserve(ResourceObservation? latest, LocalSettings current) =>
        (long)current.EffectiveRamReserveMiB(LocalSettings.DefaultRamReserveMiB((ulong)(latest?.TotalRam ?? 0))) * MiB;

    private long Unused(ResourceReservation item, ResourceObservation latest, string? device)
    {
        var reserved = device is null ? item.Cost.RamBytes : item.Cost.DeviceBytes.GetValueOrDefault(device);
        if (reserved == 0 || item.Baseline is null || reservations.Count(other => other.Endpoint == item.Endpoint && other.Cost != MemoryCost.Empty) > 1 ||
            !latest.Workers.TryGetValue(item.Endpoint, out var worker))
            return reserved;
        if (device is not null && (worker.DedicatedBytes is null || item.Baseline is { DedicatedBytes: null }))
            return reserved;
        var before = device is null ? item.Baseline?.ResidentBytes ?? 0 : item.Baseline?.DedicatedBytes?.GetValueOrDefault(device) ?? 0;
        var after = device is null ? worker.ResidentBytes : worker.DedicatedBytes!.GetValueOrDefault(device);
        return Math.Max(0, reserved - Math.Max(0, after - before));
    }

    internal void Cancel(ResourceReservation item)
    {
        lock (sync)
            if (!item.Disposed)
                RequestCancel(item.Stop);
    }

    internal void ReleaseUnstarted(ResourceReservation item)
    {
        lock (sync)
            Remove(item);
    }

    internal void Settle(ResourceReservation item, bool settled)
    {
        lock (sync)
        {
            if (!reservations.Contains(item))
                return;
            if (item.Work == ResourceWork.Execute && (item.Running || settled && !item.Settled))
                lastClient = clock.GetUtcNow();
            item.Running = false;
            item.Settled |= settled;
            if (item.Settled && item.Cost != MemoryCost.Empty)
                Interlocked.Exchange(ref settlementSample, 1);
            if (item.Settled && item.Cost == MemoryCost.Empty)
                Remove(item);
        }
        Signal();
        CapacityChanged?.Invoke();
    }

    public void ConfirmSettled(string deployment)
    {
        lock (sync)
            foreach (var item in reservations.Where(item => !item.Running && item.Deployment == deployment).ToArray())
                Settle(item, true);
    }

    private void Remove(ResourceReservation item)
    {
        reservations.Remove(item);
        item.Disposed = true;
        item.Stop.Dispose();
    }

    private static void RequestCancel(CancellationTokenSource? source)
    {
        if (source is not null && !source.IsCancellationRequested)
            _ = source.CancelAsync();
    }

    public async Task AllocationFailedAsync(ResourceReservation reservation)
    {
        if (reservation.Yolo) return;
        lock (sync)
            unsafePlacements.Add(reservation.Fingerprint);
        try
        {
            await store.UpdateAsync(data => data with
            {
                Unsafe = data.Unsafe.Append(reservation.Fingerprint).Distinct(StringComparer.Ordinal).TakeLast(1024).ToArray(),
                Profiles = data.Profiles.Select(profile =>
                    ProviderIdentity.Hash(profile.Deployment, profile.Configuration, profile.Operation.ToString()) == reservation.Fingerprint
                        ? profile with { Complete = false, Error = "The provider reported a failed memory allocation." } : profile).ToArray()
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Mango could not persist the allocation failure diagnostic.");
        }
        Changed?.Invoke();
        Signal();
    }

    public async Task RunAsync(ProviderCatalog providers, CancellationToken cancellation)
    {
        void CatalogUpdated() => CatalogChanged(providers.View);
        providers.Changed += CatalogUpdated;
        var nextSample = DateTimeOffset.MinValue;
        var sampled = DateTimeOffset.MinValue;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var now = clock.GetUtcNow();
                var interval = TimeSpan.FromSeconds(settings.Value.SampleSeconds);
                nextSample = sampled == DateTimeOffset.MinValue ? now : sampled + interval;
                // Keep the reservation until a fresh observation, without imposing the
                // entire idle sampling interval on the next sequential client request.
                if (Volatile.Read(ref settlementSample) != 0 && sampled != DateTimeOffset.MinValue)
                    nextSample = nextSample < sampled.AddSeconds(1) ? nextSample : sampled.AddSeconds(1);
                if (now >= nextSample)
                {
                    Interlocked.Exchange(ref settlementSample, 0);
                    await SampleAndApplyAsync(() => providers.ResourceView, cancellation);
                    providers.RefreshObservedStartupWork();
                    sampled = now;
                    nextSample = sampled + interval;
                }
                await AdvanceWithdrawalAsync(providers, cancellation);
                AdvanceBenchmarks(providers, cancellation);
                var delay = nextSample - clock.GetUtcNow();
                if (delay > TimeSpan.Zero)
                    await wake.WaitAsync(delay, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            providers.Changed -= CatalogUpdated;
            Interlocked.Exchange(ref stopping, 1);
            lock (sync)
            {
                RequestCancel(benchmarkStop);
                foreach (var lease in reservations)
                    RequestCancel(lease.Stop);
            }
            try
            {
                if (benchmark is not null)
                    await benchmark;
                if (release is not null)
                    await release;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    internal Task SampleAndApplyAsync(Func<CatalogView> view, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { ApplyObservation(sample(view(), clock.GetUtcNow())); }
        catch (Win32Exception)
        {
            ApplyObservation(new(clock.GetUtcNow(), 0, 0, null, null, [], null, [], false,
                "Local resource observations are temporarily unavailable."));
        }
        CapacityChanged?.Invoke();
        return Task.CompletedTask;
    }

    private void WarnTelemetry(string? limitation)
    {
        if (telemetryWarning) return;
        telemetryWarning = true;
        var reason = $"{limitation ?? "Mango resource telemetry is incomplete."} Serving continues with available provider evidence.";
        System.Diagnostics.Trace.TraceWarning(reason);
        lastEvent = new(clock.GetUtcNow(), reason,
            false, false, null, null, null);
        Changed?.Invoke();
    }

    internal void ApplyObservation(ResourceObservation latest)
    {
        lock (sync)
        {
            var current = settings.Value;
            if (latest.At > clock.GetUtcNow() || observed is { } newer && latest.At < newer.At)
                return;
            if (observed is { } previous && latest.At - previous.At > TimeSpan.FromSeconds(current.SampleSeconds + 3))
                highSince = null;
            observed = latest;
            if (latest.Hardware is not null && latest.TotalRam > 0) hardwareObservation = latest;
            if (!ReliableReleaseObservation(latest)) WarnTelemetry(latest.Limitation);
            else telemetryWarning = false;
            sampleNumber++;
            nextObservation.TrySetResult();
            nextObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var item in reservations.Where(item => item.Settled && item.Sample < sampleNumber).ToArray())
                Remove(item);
            ObserveBenchmark(latest);
            // Only sustained, attributable external usage starts an automatic pause.
            var external = current.ActivityMonitoring && latest.WorkerAttribution &&
                (latest.ExternalCpu >= current.CpuCutoffPercent || latest.ExternalGpu >= current.GpuCutoffPercent);
            highSince = external ? highSince ?? latest.At : null;
            if (status.State == ContributionState.Fault)
                return;
            if (current.Role == LocalRole.Leech)
            {
                if (status.State is not (ContributionState.ManualLeech or ContributionState.Withdrawing))
                    BeginWithdrawal("Local leech mode is enabled.");
                return;
            }
            if (status.State == ContributionState.Withdrawing && withdraw)
                return;
            var high = external;
            if (status.State == ContributionState.Cooldown)
            {
                if (high)
                    quietSince = null;
                else
                    quietSince ??= latest.At;
                var until = quietSince?.AddSeconds(current.CooldownSeconds);
                if (until <= latest.At)
                    SetStatus(new(ContributionState.Contributor, null, null));
                else
                    status = status with { QuietUntil = until };
                return;
            }
            if (latest.At - highSince >= Sustained)
                BeginWithdrawal(ExternalActivity, WithdrawalCause.ExternalActivity);
            else if (status.State is ContributionState.ManualLeech or ContributionState.Withdrawing)
                SetStatus(new(ContributionState.Contributor, null, null));
        }
    }

    private void BeginWithdrawal(string reason, WithdrawalCause cause = WithdrawalCause.Safety)
    {
        lock (sync)
        {
            if (withdraw || release is not null)
                return;
            withdraw = true;
            withdrawalCause = cause;
            quietSince = null;
            lastEvent = new(clock.GetUtcNow(), reason, reservations.Any(item => item.Running && item.Work == ResourceWork.Load),
                reservations.Any(item => item.Running && item.Work != ResourceWork.Load),
                observed?.FreeRam, observed?.ExternalCpu, observed?.ExternalGpu);
            SetStatus(new(ContributionState.Withdrawing, reason, null));
            RequestCancel(benchmarkStop);
            foreach (var lease in reservations)
                RequestCancel(lease.Stop);
        }
        Signal();
    }

    private void SetStatus(ResourceStatus next)
    {
        if (status == next)
            return;
        if (next.State == ContributionState.Contributor)
            withdrawalCause = WithdrawalCause.Safety;
        status = next;
        Changed?.Invoke();
    }

    internal async Task AdvanceWithdrawalAsync(ProviderCatalog providers, CancellationToken cancellation)
    {
        if (withdraw && release is null)
        {
            beforeRelease = observed;
            release = providers.ReleaseManagedAsync(cancellation, includeYolo: true);
            _ = release.ContinueWith(_ => Signal(), TaskScheduler.Default);
            return;
        }
        if (release is { IsCompleted: true } finished)
        {
            var result = await finished;
            string? error = result.Error;
            lock (sync)
            {
                foreach (var endpoint in result.Released)
                {
                    var verification = VerifyRelease(endpoint, beforeRelease, observed);
                    if (verification is null)
                        ConfirmReleased(providers, endpoint.Id);
                    else
                        error ??= verification;
                }
                release = null;
                withdraw = false;
                if (error is not null && lastEvent is { } activity)
                    lastEvent = activity with { At = clock.GetUtcNow(), Reason = error };
                if (settings.Value.Role == LocalRole.Leech)
                    SetStatus(error is null ? new(ContributionState.ManualLeech, "Local leech mode is enabled.", null) :
                        new(ContributionState.Fault, error, null));
                else if (withdrawalCause == WithdrawalCause.ExternalActivity)
                    SetStatus(new(ContributionState.Cooldown, error is null ? ExternalActivity : $"{ExternalActivity} {error}", null));
                else
                    SetStatus(new(ContributionState.Contributor, null, null));
            }
        }
    }

    private void ConfirmReleased(ProviderCatalog providers, Guid endpoint)
    {
        lock (sync)
        {
            providers.ConfirmReleased(endpoint, includeYolo: true);
            foreach (var lease in reservations.Where(item => item.Endpoint == endpoint && !item.Running).ToArray())
                Settle(lease, true);
        }
    }

    private bool ReliableReleaseObservation(ResourceObservation value) =>
        value.At <= clock.GetUtcNow() && clock.GetUtcNow() - value.At <= TimeSpan.FromSeconds(settings.Value.SampleSeconds + 5) &&
        value.TotalRam > 0 && value.Hardware is not null && value.WorkerAttribution &&
        value.ExternalCpu is not null && value.ExternalGpu is not null &&
        value.Devices.All(device => device.Integrated || device.TotalBytes is not null && device.UsedBytes is not null);

    private static string? VerifyRelease(ReleasedEndpoint endpoint, ResourceObservation? before, ResourceObservation? after)
    {
        if (endpoint.StoppedProcess is not { } stopped) return null;
        var prior = before?.Workers.GetValueOrDefault(endpoint.Id);
        var remaining = after?.Workers.GetValueOrDefault(endpoint.Id);
        if (new[] { stopped }.Concat(prior?.Processes ?? []).Concat(remaining?.Processes ?? [])
            .Distinct().Any(WindowsObservation.ProcessExists))
            return "A worker from the managed provider tree is still running.";
        if (remaining is not null)
            System.Diagnostics.Trace.TraceWarning("A stopped provider has a stale worker observation; all tracked processes are gone.");
        return null;
    }

    private static bool VerifiedMemoryDrop(WorkerMemory before, WorkerMemory after, bool dedicatedDevices)
    {
        static bool Dropped(long prior, long remaining) => prior - remaining >= Math.Clamp(prior / 16, MiB, 16 * MiB);
        if (dedicatedDevices && (before.DedicatedBytes is null || after.DedicatedBytes is null))
            return false;
        var dedicated = before.DedicatedBytes?.Where(item => item.Value >= 16 * MiB).ToArray() ?? [];
        if (dedicated.Any(item => !Dropped(item.Value, after.DedicatedBytes!.GetValueOrDefault(item.Key))))
            return false;
        var shared = before.SharedGpuBytes is >= 16 * MiB && after.SharedGpuBytes is { } remainingShared &&
            Dropped(before.SharedGpuBytes.Value, remainingShared);
        if (before.SharedGpuBytes is >= 16 * MiB && !shared)
            return false;
        return Dropped(before.ResidentBytes, after.ResidentBytes) || dedicated.Length != 0 || shared;
    }

    public void RetryRelease()
    {
        lock (sync)
            if (settings.Value.Role == LocalRole.Leech && status.State == ContributionState.Fault)
                BeginWithdrawal("Checking that managed inference resources have been released.");
    }

    public void Dispose()
    {
        settings.Changed -= SettingsChanged;
        lock (sync)
            foreach (var item in reservations.ToArray())
                Remove(item);
        windows?.Dispose();
        linux?.Dispose();
        mac?.Dispose();
        wake.Dispose();
    }
}
