using System.Net;
using Mango.Host;
using Mango.Providers;
using Mango.Resources;

internal static class MacContributorChecks
{
    public static async Task RunAsync(string root)
    {
        Check(LocalSettings.SupportsContribution(false, false, true) && !LocalSettings.SupportsContribution(false, false, false),
            "macOS supports contribution while unknown platforms remain restricted");
        Check(new LocalSettings().Role == LocalRole.Leech, "fresh macOS installation retains owner-controlled Leech default");
        Check(ProviderSecrets.Open(ProviderSecrets.Protect("fixture-token")) == "fixture-token", "provider credential roundtrip");
        Check(MacObservation.CpuPercent([uint.MaxValue - 4, 10, 20, 0], [5, 10, 30, 0]) == 50,
            "Darwin CPU counter rollover preserves the actual interval");
        var listeners = MacObservation.ParseListeners("p101\nn127.0.0.1:12491\np102\nn[::1]:12492\np103\nn*:12493\n");
        Check(MacObservation.ListenerOwners(new("http://127.0.0.1:12491"), listeners).SequenceEqual([101]) &&
            MacObservation.ListenerOwners(new("http://[::1]:12492"), listeners).SequenceEqual([102]) &&
            MacObservation.ListenerOwners(new("http://127.0.0.1:12493"), listeners).SequenceEqual([103]) &&
            MacObservation.ListenerOwners(new("http://100.64.1.2:12491"), listeners).Length == 0 &&
            MacObservation.ListenerOwners(new("http://127.0.0.1:12491"), listeners.Append(new(104, IPAddress.Loopback, 12491))).Length == 2,
            "listener attribution resolves exact local ports and refuses ambiguous or remote roots");
        CheckGpuAttribution();
        CheckRestrictedGpuProcesses();
        if (OperatingSystem.IsMacOS()) CheckNativeObservation();
        await CheckYieldAsync(root);
        await CheckYieldAsync(root, gpuOnly: true);
        Console.WriteLine("macOS contributor process attribution, GPU counter gaps, simulated yield/resume and role checks passed.");
    }

    private static void CheckNativeObservation()
    {
        using var observation = new MacObservation();
        var view = new CatalogView([], [], null, null);
        var first = observation.Sample(view, DateTimeOffset.UtcNow);
        var second = observation.Sample(view, DateTimeOffset.UtcNow);
        Check(first.TotalRam > 0 && second.WorkerAttribution,
            "native Darwin memory and current-process identity/counter layouts are readable");
        Console.WriteLine($"Native macOS observations: RAM={second.TotalRam}, GPUs={second.Devices.Length}, " +
            $"limitation={second.Limitation ?? "none"}.");
    }

    private static void CheckGpuAttribution()
    {
        var now = DateTimeOffset.UtcNow;
        var processes = new Dictionary<int, MacObservation.ProcessStat>
        {
            [10] = new(10, 1, 10, 0, 0), [20] = new(20, 1, 20, 0, 0)
        };
        var managed = new HashSet<(int, long)> { (10, 10) };
        MacGpuObservation.Snapshot Frame(ulong own, ulong external) => new(
            [new("gpu", "Apple GPU", true, null, null)], new() { ["gpu"] = 100 },
            [new("gpu", 100, 10, own), new("gpu", 200, 20, external)], true);
        var gpu = new MacGpuObservation();
        Check(gpu.Sample(Frame(0, 0), processes, managed, now, true).External is null, "first GPU sample is unknown");
        var internalOnly = gpu.Sample(Frame(2_000_000_000, 0), processes, managed, now.AddSeconds(2), true);
        Check(internalOnly is { External: 0, Total: 100 }, "managed Splash GPU activity is excluded from external activity");
        Check(gpu.Sample(Frame(4_000_000_000, 1_800_000_000), processes, managed, now.AddSeconds(4), true).External == 90,
            "external GPU work is measured alongside provider inference");
        Check(gpu.Sample(Frame(4_000_000_000, 1), processes, managed, now.AddSeconds(6), true).External is null,
            "reset GPU queue counters remain unknown");
        processes[20] = processes[20] with { Start = 21 };
        Check(gpu.Sample(Frame(4_000_000_000, 2), processes, managed, now.AddSeconds(8), true).External is null,
            "a reused process ID cannot inherit GPU attribution");
        Check(gpu.Sample(Frame(5_000_000_000, 2) with { Complete = false }, processes, managed, now.AddSeconds(10), true).External is null,
            "missing driver counters never substitute total GPU activity for external work");
    }

    private static void CheckRestrictedGpuProcesses()
    {
        var now = DateTimeOffset.UtcNow;
        var processes = Enumerable.Range(0, 29).ToDictionary(index => 1000 + index,
            index => new MacObservation.ProcessStat(1000 + index, 1, 1000 + index, 0, 0));
        var managed = new HashSet<(int Id, long Start)> { (1000, 1000), (1001, 1001) };
        // The reported Mac has 33 distinct clients, ten positive counters, and
        // four system PIDs denied by PROC_PIDTBSDINFO despite complete IOKit data.
        MacGpuObservation.Snapshot Frame(int step) => new(
            [new("gpu", "Apple GPU", true, null, null)], new() { ["gpu"] = 100 },
            Enumerable.Range(0, 33).Select(index => new MacGpuObservation.Client("gpu", (ulong)(100 + index), 1000 + index,
                (ulong)(index < 6 || index >= 29 ? 100 : 0) + (ulong)step * (index switch
                { 0 => 1_200_000_000UL, 1 => 600_000_000UL, 2 => 400_000_000UL, >= 29 => 350_000_000UL, _ => 0 }))).ToArray(), true);
        var gpu = new MacGpuObservation();
        double? Sample(int step, MacGpuObservation.Snapshot? frame = null, bool attributed = true) =>
            gpu.Sample(frame ?? Frame(step), processes, managed, now.AddSeconds(step * 2), attributed).External;
        Check(Sample(0) is null && Sample(1) == 90 && Sample(2) == 90,
            "stable IOKit client lifetimes retain external GPU work from four protected system processes");
        var ownOnly = new MacGpuObservation();
        var baseline = Frame(0);
        ownOnly.Sample(baseline, processes, managed, now, true);
        var ownFrame = Frame(1);
        ownFrame = ownFrame with { Clients = ownFrame.Clients.Select((client, index) =>
            index < 2 ? client : baseline.Clients[index]).ToArray() };
        Check(ownOnly.Sample(ownFrame, processes, managed, now.AddSeconds(2), true).External == 0,
            "protected idle clients do not turn managed GPU work or total device use into external activity");

        var original = Frame(3);
        Check(Sample(3, original with { Clients = original.Clients.Append(original.Clients[^1] with { Process = 9000 }).ToArray() }) is null,
            "one registry identity with ambiguous owner PIDs is a gap");
        Check(Sample(4) is null && Sample(5) == 90, "two complete snapshots restore accounting after ambiguous ownership");
        Check(Sample(6, Frame(6) with { Complete = false }) is null && Sample(7) is null && Sample(8) == 90,
            "driver counter loss requires fresh complete evidence before resuming");
        var reset = Frame(9);
        reset.Clients[^1] = reset.Clients[^1] with { Nanoseconds = 1 };
        Check(Sample(9, reset) is null, "protected-process GPU counter rollback is a gap");
        // Establish a fresh baseline after the reset before testing identity changes.
        Sample(10);
        Check(Sample(11) == 90, "stable monotonic records resume after a counter reset");
        var replacement = Frame(12);
        replacement.Clients[^1] = replacement.Clients[^1] with { RegistryId = 9999 };
        Check(Sample(12, replacement) is null && Sample(13) is null && Sample(14) == 90,
            "replacement registry lifetimes do not inherit counters for an inaccessible PID");
        var pidReuse = Frame(15);
        pidReuse.Clients[^1] = pidReuse.Clients[^1] with { Process = 9999 };
        Check(Sample(15, pidReuse) is null && Sample(16) is null && Sample(17) == 90,
            "a changed owner PID cannot inherit a registry client's previous sample");
        processes[1032] = new(1032, 1, 1032, 0, 0);
        Check(Sample(18) is null && Sample(19) == 90, "newly readable process metadata starts a fresh interval");
        processes[1032] = processes[1032] with { Start = 2000 };
        Check(Sample(20) is null && Sample(21) == 90, "known PID reuse remains a gap even with stable registry counters");
        processes.Remove(1032);
        Check(Sample(22) is null && Sample(23) == 90, "losing external BSD metadata can settle on the client lifetime");
        Check(Sample(24, attributed: false) is null && Sample(25) is null && Sample(26) == 90,
            "ambiguous managed attribution gaps both ends of the interval");
        processes.Remove(1000);
        Check(Sample(27) is null, "an inaccessible managed worker must never become an external fallback");
        processes[1000] = new(1000, 1, 1000, 0, 0);
        Check(Sample(28) is null && Sample(29) == 90, "restored worker identity requires a fresh stable interval");
        var lost = Frame(30);
        Check(Sample(30, lost with { Clients = lost.Clients[..^1] }) is null && Sample(31) is null && Sample(32) == 90,
            "client disappearance and reappearance preserve counter gaps");
    }

    private static async Task CheckYieldAsync(string root, bool gpuOnly = false)
    {
        const ulong GiB = 1024 * 1024 * 1024;
        var directory = Directory.CreateDirectory(Path.Combine(root, gpuOnly ? "mac-contribution-gpu" : "mac-contribution")).FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor, CooldownSeconds = 4 });
        var clock = new Clock();
        var external = false;
        var reused = false;
        var ambiguous = false;
        var missing = false;
        var unreadableChild = false;
        var total = 0u;
        var idle = 0u;
        var splash = 0UL;
        var ownGpu = 0UL;
        var externalGpu = 0UL;
        await using var fixture = await GenericProviderChecks.StartFixtureAsync();
        var uri = new Uri(fixture.Urls.Single());
        using var observation = new MacObservation(_ =>
        {
            total += 200;
            if (!external || gpuOnly) idle += 20;
            if (!external || gpuOnly) splash += 1_800_000_000;
            ownGpu += 1_800_000_000;
            if (external && gpuOnly) externalGpu += 1_800_000_000;
            var processes = new Dictionary<int, MacObservation.ProcessStat>
            {
                [101] = new(101, 1, 100, 0, 1024),
                [102] = new(102, 101, reused ? 90 : 110, splash, 2048), // adapter -> Splash
                [103] = new(103, 102, 120, 0, 4096, !unreadableChild), // Splash -> vision helper
                [Environment.ProcessId] = new(Environment.ProcessId, 1, 1, 0, 1024)
            };
            if (missing) processes.Remove(101);
            return new MacObservation.Snapshot(16 * GiB, 12 * GiB, [total, 0, idle, 0], 1,
                processes, ambiguous ? [new(101, IPAddress.Loopback, uri.Port), new(104, IPAddress.Loopback, uri.Port)] :
                    [new(101, IPAddress.Loopback, uri.Port)], gpuOnly ?
                    new([new("gpu", "Apple GPU", true, null, null)], new() { ["gpu"] = 100 },
                        [new("gpu", 100, 102, ownGpu), new("gpu", 200, 90001, externalGpu)], true) : new([], [], [], false));
        });
        using var resources = new ResourceProtection(directory, settings, observation.Sample, () => (16 * GiB, 12 * GiB), clock);
        await resources.InitializeAsync();
        await using var providers = new ProviderCatalog(directory, resources);
        await providers.InitializeAsync();
        await providers.ConfigureAsync(new(null, ProviderProfile.Generic, ProviderMode.Managed,
            uri.GetLeftPart(UriPartial.Authority), "mango-fixture-token", false, null, null), default);
        await resources.InspectStartupAsync(providers, default);
        clock.Advance(2);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        var attributed = resources.Observation!;
        Check(attributed.WorkerAttribution && attributed.Workers.Values.Single().Processes.SequenceEqual([101, 102, 103]) &&
            attributed.Workers.Values.Single().ResidentBytes == 7168 && attributed.ExternalCpu < 1,
            "adapter, Splash and helper descendants are attributed once without self-triggering CPU yield");
        reused = true;
        clock.Advance(2);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        Check(resources.Observation!.Workers.Values.Single().Processes.SequenceEqual([101]) && !resources.Observation.WorkerAttribution,
            "PID reuse excludes stale descendants and leaves the churn interval unattributed");
        reused = false;
        ambiguous = true;
        clock.Advance(2);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        Check(!resources.Observation!.WorkerAttribution && resources.Observation.ExternalCpu is null,
            "ambiguous listeners expose an attribution gap");
        ambiguous = false;
        missing = true;
        clock.Advance(2);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        Check(!resources.Observation!.WorkerAttribution, "unreadable provider identity remains unknown");
        missing = false;
        unreadableChild = true;
        clock.Advance(2);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        Check(!resources.Observation!.WorkerAttribution && resources.Observation.ExternalCpu is null,
            "an unreadable Splash helper cannot be silently omitted from managed attribution");
        unreadableChild = false;
        var model = providers.View.Models.First();
        await providers.ManageAsync(model.Id, load: true, default);
        external = true;
        for (var sample = 0; sample < 9; sample++)
        {
            clock.Advance(2);
            await resources.SampleAndApplyAsync(() => providers.View, default);
        }
        Check(resources.Status.State == ContributionState.Withdrawing && settings.Value.Role == LocalRole.Contributor,
            "sustained measured external activity yields without rewriting the owner role");
        if (gpuOnly)
            Check(resources.Observation!.ExternalCpu < settings.Value.CpuCutoffPercent && resources.Observation.ExternalGpu == 90,
                "protected-system GPU work alone triggers yield while Splash CPU/GPU work remains attributed");
        await FinishWithdrawalAsync(resources, providers);
        Check(resources.Status.State == ContributionState.Cooldown && providers.View.Models.All(item => item.Instance is null),
            "activity yield confirms managed HTTP unload before quiet cooldown");
        // The cumulative host idle counter must remain monotonic across a load change.
        external = false;
        for (var sample = 0; sample < 5; sample++)
        {
            clock.Advance(2);
            await resources.SampleAndApplyAsync(() => providers.View, default);
        }
        Check(resources.ServingAllowed && resources.Status.State == ContributionState.Contributor,
            "simulated quiet cooldown resumes eligible contribution");
        await settings.UpdateAsync(current => current with { Role = LocalRole.Leech });
        await FinishWithdrawalAsync(resources, providers);
        clock.Advance(20);
        await resources.SampleAndApplyAsync(() => providers.View, default);
        Check(!resources.ServingAllowed && settings.Value.Role == LocalRole.Leech, "manual Leech survives automatic quiet resume");
    }

    private static async Task FinishWithdrawalAsync(ResourceProtection resources, ProviderCatalog providers)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (resources.Status.State == ContributionState.Withdrawing)
        {
            await resources.AdvanceWithdrawalAsync(providers, deadline.Token);
            if (resources.Status.State == ContributionState.Withdrawing) await Task.Delay(10, deadline.Token);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
