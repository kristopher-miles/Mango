using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mango.Host;
using Mango.Providers;
using Mango.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

internal static class BasaltSwapChecks
{
    public static async Task FixtureAsync(string[] args)
    {
        string Arg(string name) => args[Array.IndexOf(args, name) + 1];
        var config = Arg("--config");
        if (File.Exists(config + ".fail-start")) return;
        var authorization = "Bearer " + await File.ReadAllTextAsync(Arg("--api-key-file"));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(config));
        var alias = json.RootElement.GetProperty("models")[0].GetProperty("alias").GetString()!;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:" + Arg("--port"));
        await using var app = builder.Build();
        app.MapGet("/health", () => new { service = "basalt", model = alias,
            loaded = !File.Exists(config + ".hold-ready"), max_context = 8192 });
        app.MapGet("/status", () => File.Exists(config + ".status-fail") ? Results.StatusCode(503)
            : File.Exists(config + ".status-unknown") ? Results.Json(new { })
            : File.Exists(config + ".status-malformed") ? Results.Json(new { busy = "false", queued = -1 })
            : Results.Json(new { busy = File.Exists(config + ".chat-active") || File.Exists(config + ".busy"),
                queued = File.Exists(config + ".queued") ? 1 : 0 }));
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            if (context.Request.Headers.Authorization != authorization) return Results.Unauthorized();
            await File.WriteAllTextAsync(config + ".chat-active", "", context.RequestAborted);
            try
            {
                while (File.Exists(config + ".hold-chat")) await Task.Delay(10, context.RequestAborted);
                return Results.Json(new { id = "basalt-port-fallback" });
            }
            finally { File.Delete(config + ".chat-active"); }
        });
        app.MapPost("/v1/unload", async (HttpContext context) =>
        {
            await File.AppendAllTextAsync(config + ".unload-calls", "called\n");
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        await File.WriteAllTextAsync(config + ".started", Environment.ProcessId.ToString());
        await app.RunAsync();
    }

    public static async Task RunAsync(string root)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = deadline.Token;
        var directory = Directory.CreateDirectory(Path.Combine(root, "basalt-swap")).FullName;
        var executable = Path.Combine(AppContext.BaseDirectory, "basalt.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Mango.Tests.exe"), executable, true);
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor, BenchmarkPolicy = BenchmarkPolicy.Never,
            CooldownSeconds = 4 });
        var clock = new Clock();
        using var windows = new WindowsObservation();
        const long ram = 64L * 1024 * 1024 * 1024;
        using var resources = new ResourceProtection(directory, settings,
            (_, at) => new(at, ram, ram, 0, 0, [], "Swap fixture", [], true, null), clock: clock);
        await resources.InitializeAsync();
        await using var catalog = new ProviderCatalog(directory, resources);
        await catalog.InitializeAsync();
        var configs = new List<string>();
        foreach (var alias in new[] { "swap-a", "swap-b", "swap-c" })
        {
            var config = Path.Combine(directory, alias + ".json");
            configs.Add(config);
            var pack = Path.Combine(directory, alias + ".basalt");
            await File.WriteAllTextAsync(pack, "fixture", ct);
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
            {
                models = new[] { new { alias, model = pack } },
                engine = new Dictionary<string, int> { ["conversation-cache-disk-mib"] = 1024 }
            }), ct);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            await catalog.ConfigureAsync(new(null, ProviderProfile.Basalt, ProviderMode.Managed,
                $"http://127.0.0.1:{port}", null, false, executable, config), ct);
        }
        var first = catalog.View.Models.Single(m => m.Model.NativeId == "swap-a");
        var second = catalog.View.Models.Single(m => m.Model.NativeId == "swap-b");
        CheckWorkers(0);
        var cold = catalog.ResourceView;
        var endpoint = cold.Endpoints[0];
        Check(!windows.Sample(cold with { Endpoints = [endpoint with { ExactProcessIds = null,
                OwnedProcessId = Environment.ProcessId }] }, clock.GetUtcNow()).WorkerAttribution,
            "unknown Basalt job observation never falls back to a stale root or configured listener");
        Check(!windows.Sample(cold with { Endpoints = [endpoint with { ExactProcessIds = [int.MaxValue] }] },
                clock.GetUtcNow()).WorkerAttribution, "unreadable exact Basalt worker remains unattributed");
        Check(windows.Sample(cold with { Endpoints = [endpoint with { Online = false,
                OwnedProcessId = null, ExactProcessIds = [Environment.ProcessId] }] }, clock.GetUtcNow())
                .Workers[endpoint.Id].Processes.SequenceEqual([Environment.ProcessId]),
            "fresh job workers are attributed even while inventory reports the Basalt endpoint offline");
        Check(!windows.Sample(cold with { Endpoints = [endpoint with { Profile = ProviderProfile.Generic }] },
                clock.GetUtcNow()).WorkerAttribution, "other managed adapters still require a worker or listener");
        Check(windows.Sample(cold with { Endpoints = [endpoint with { Profile = ProviderProfile.Strata,
                HostReserved = true }] }, clock.GetUtcNow()).WorkerAttribution &&
            !windows.Sample(cold with { Endpoints = [endpoint with { Profile = ProviderProfile.Strata,
                HostReserved = true, ExactProcessIds = null }] }, clock.GetUtcNow()).WorkerAttribution,
            "exclusive Strata retains known-empty and unknown job semantics");
        var failStart = configs[0] + ".fail-start";
        await File.WriteAllTextAsync(failStart, "", ct);
        try
        {
            await catalog.ManageAsync(first.Id, true, ct);
            throw new Exception("Expected the fixture to exit before serving");
        }
        catch (ProviderFailure error) when (error.Message == "Basalt exited before the configured model was ready.") { }
        File.Delete(failStart);
        var firstEndpoint = catalog.View.Endpoints.Single(e => e.Id == first.EndpointId);
        Check(firstEndpoint.OwnedProcessId is null && !catalog.HasUnsettled(first.Id),
            "confirmed Basalt startup exit leaves the deployment eligible to retry");
        CheckWorkers(0);

        // Keep another listener on the preferred port through startup and the first model swap.
        using var occupied = new TcpListener(IPAddress.Loopback, new Uri(firstEndpoint.Address).Port)
            { ExclusiveAddressUse = true };
        occupied.Start();
        var holdReady = configs[0] + ".hold-ready";
        await File.WriteAllTextAsync(holdReady, "", ct);
        var loading = catalog.ManageAsync(first.Id, true, ct);
        try
        {
            using var startupDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(configs[0] + ".started")) await Task.Delay(10, startupDeadline.Token);
            CheckSettling(CheckWorkers(1));
            Check(!loading.IsCompleted, "job ownership is observable before Basalt readiness");
        }
        finally { File.Delete(holdReady); }
        await loading;
        var loadedObservation = CheckWorkers(1);
        var workerIds = loadedObservation.Workers.Values.SelectMany(worker => worker.Processes).ToHashSet();
        Check(WindowsObservation.ExternalGpuUse(workerIds.Select(pid => new GpuCounters.EngineUse(pid, "fixture", 95)), workerIds) == 0 &&
            WindowsObservation.ExternalGpuUse(workerIds.Select(pid => new GpuCounters.EngineUse(pid, "fixture", 95))
                .Append(new(int.MaxValue, "fixture", 80)), workerIds) == 80,
            "all owned Basalt inference engines are excluded from external GPU activity");
        Check(catalog.View.Models.Single(m => m.Id == first.Id).Instance is { Busy: false },
            "Basalt becomes ready on another loopback port while the preferred port is occupied");
        var chat = new DefaultHttpContext();
        chat.Request.ContentType = "application/json";
        chat.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {"model":"swap-a","messages":[{"role":"user","content":"test the fallback port"}],"max_tokens":1}
            """));
        chat.Response.Body = new MemoryStream();
        using var firstRequest = await catalog.ReadInferenceAsync(InferenceOperation.Chat, chat, ct);
        var initial = catalog.TryStart(firstRequest, first.Id);
        var served = await (initial.Execute ?? throw new InvalidOperationException("No Basalt execution slot"))(chat, ct);
        Check(served is { Settled: true, Failure: null } &&
            System.Text.Encoding.UTF8.GetString(((MemoryStream)chat.Response.Body).ToArray()).Contains("basalt-port-fallback", StringComparison.Ordinal),
            "inference uses the fallback port with the correct per-run credential");
        var oldPid = catalog.View.Endpoints.Single(e => e.Id == first.EndpointId).OwnedProcessId;
        using var oldOwner = Process.GetProcessById(oldPid ?? throw new Exception("Missing job owner"));
        using var oldServer = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(configs[0] + ".started", ct)));
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {"model":"swap-b","messages":[{"role":"user","content":"hi"}],"max_tokens":1}
            """));
        using var request = await catalog.ReadInferenceAsync(InferenceOperation.Chat, context, ct);
        var placement = catalog.Placement(request.Shape, second.Id) ?? throw new Exception("No cold placement");
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        prompt.CancelAfter(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        await catalog.PreparePlacementAsync(placement, _ =>
        {
            Check(oldOwner.HasExited && oldServer.HasExited && !File.Exists(configs[1] + ".started"),
                "scheduler releases the old Windows job before starting the replacement");
            return Task.CompletedTask;
        }, prompt.Token);
        Check(catalog.View.Models.Single(m => m.Id == first.Id).Instance is null &&
            catalog.View.Endpoints.Single(e => e.Id == first.EndpointId).OwnedProcessId is null &&
            catalog.View.Models.Single(m => m.Id == second.Id).Instance is not null,
            $"replacement loaded promptly ({watch.Elapsed.TotalMilliseconds:F0} ms)");
        CheckNoUnloadCalls();
        CheckSettling(CheckWorkers(1));

        using var secondOwner = Process.GetProcessById(catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId!.Value);
        using var secondServer = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(configs[1] + ".started", ct)));
        prompt.CancelAfter(TimeSpan.FromSeconds(5));
        watch.Restart();
        await catalog.ManageAsync(second.Id, false, prompt.Token);
        Check(secondOwner.HasExited && secondServer.HasExited &&
            catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId is null &&
            catalog.View.Models.Single(m => m.Id == second.Id).Instance is null,
            $"manual unload promptly releases the owned job ({watch.Elapsed.TotalMilliseconds:F0} ms)");
        CheckNoUnloadCalls();
        CheckSettling(CheckWorkers(0));
        await catalog.ManageAsync(second.Id, true, ct);
        var release = await catalog.ReleaseManagedAsync(ct, includeYolo: true);
        Check(release.Error is null && catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId is null,
            "safety release still stops the owned job");
        CheckNoUnloadCalls();
        CheckWorkers(0);
        foreach (var signal in new[] { "cpu", "gpu" })
        {
            await catalog.ManageAsync(first.Id, true, ct);
            CheckWorkers(1);
            for (var i = 0; i <= 6; i++)
            {
                clock.Advance(2);
                resources.ApplyObservation(CheckWorkers(1) with { WorkerAttribution = false,
                    ExternalCpu = 100, ExternalGpu = 100 });
            }
            Check(resources.ServingAllowed, "unknown attribution cannot trigger withdrawal");
            // Use native job attribution with deterministic activity counters and simulated time.
            for (var i = 0; i <= 6; i++)
            {
                clock.Advance(2);
                resources.ApplyObservation(CheckWorkers(1) with { ExternalCpu = signal == "cpu" ? 100 : 0,
                    ExternalGpu = signal == "gpu" ? 100 : 0 });
            }
            Check(resources.Status.State == ContributionState.Withdrawing,
                $"sustained external {signal} triggers Basalt withdrawal with cold siblings");
            using var releaseDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            releaseDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (resources.Status.State != ContributionState.Cooldown)
            {
                await resources.AdvanceWithdrawalAsync(catalog, releaseDeadline.Token);
                await Task.Delay(10, releaseDeadline.Token);
            }
            Check(catalog.View.Models.All(model => model.Instance is null) &&
                settings.Value.Role == LocalRole.Contributor && !resources.ServingAllowed &&
                resources.Status.Reason == "Sustained external CPU or GPU activity.",
                $"external {signal} releases the job and enters cooldown without changing the owner role");
            for (var i = 0; i < 4; i++)
            {
                clock.Advance(2);
                resources.ApplyObservation(CheckWorkers(0) with { ExternalCpu = 0, ExternalGpu = 0 });
                if (i < 2) Check(!resources.ServingAllowed, "quiet cooldown is honored");
            }
            Check(resources.ServingAllowed, $"quiet Basalt resumes after simulated {signal} cooldown");
            await catalog.ManageAsync(second.Id, true, ct);
            CheckWorkers(1);
            await catalog.ManageAsync(second.Id, false, ct);
        }
        CheckNoUnloadCalls();
        await CheckOccupancyAsync();
        Console.WriteLine("Basalt swap checks passed.");

        async Task CheckOccupancyAsync()
        {
            async Task ChatAsync(Deployment model)
            {
                var chatContext = new DefaultHttpContext();
                chatContext.Request.ContentType = "application/json";
                chatContext.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new {
                    model = model.Model.NativeId, messages = new[] { new { role = "user", content = "occupancy regression" } }, max_tokens = 1
                }));
                chatContext.Response.Body = new MemoryStream();
                using var payload = await catalog.ReadInferenceAsync(InferenceOperation.Chat, chatContext, ct);
                var place = catalog.Placement(payload.Shape, model.Id) ?? throw new Exception("Missing occupancy placement");
                if (place.Model.Instance is null) await catalog.PreparePlacementAsync(place, _ => Task.CompletedTask, ct);
                var start = catalog.TryStart(payload, model.Id);
                var result = await (start.Execute ?? throw new Exception(start.Reason))(chatContext, ct);
                Check(result is { Settled: true, Failure: null }, "occupancy fixture inference completes successfully");
            }

            ServingPlacement Replacement() => catalog.Placement(request.Shape, second.Id) ?? throw new Exception("Missing replacement");
            async Task RejectAsync(Func<Task> action, string reason)
            {
                try { await action(); throw new Exception("Unsafe lifecycle operation: " + reason); }
                catch (ProviderFailure error) when (error.Status is 409 or 503 or 502) { }
                Check(catalog.View.Endpoints.Single(e => e.Id == first.EndpointId).OwnedProcessId.HasValue &&
                    catalog.View.Models.Single(m => m.Id == second.Id).Instance is null, reason);
            }
            async Task RejectBothAsync(string reason)
            {
                await RejectAsync(() => catalog.PreparePlacementAsync(Replacement(), _ => Task.CompletedTask, ct), reason + " blocks a different target");
                await RejectAsync(() => catalog.ManageAsync(first.Id, false, ct), reason + " blocks manual unload");
            }

            await ChatAsync(first);
            Check(catalog.View.Models.Single(m => m.Id == first.Id).Available, "cold chat leaves Basalt warm and available");
            await File.WriteAllTextAsync(configs[0] + ".hold-chat", "", ct);
            var inference = ChatAsync(first);
            try
            {
                while (!File.Exists(configs[0] + ".chat-active")) await Task.Delay(10, ct);
                await catalog.RefreshAsync(first.EndpointId, ct);
                Check(catalog.View.Models.Single(m => m.Id == first.Id) is { Busy: true, Instance.Busy: true },
                    "provider refresh during inference records both active and native busy");
                await RejectBothAsync("active inference after refresh");
            }
            finally { File.Delete(configs[0] + ".hold-chat"); }
            await inference;
            Check(catalog.View.Models.Single(m => m.Id == first.Id) is { Busy: false, Instance.Busy: false, Available: true },
                "settled completion reobserves cached busy without another resident request");

            await File.WriteAllTextAsync(configs[0] + ".busy", "", ct);
            await RejectBothAsync("new native work after cached idle inventory");
            await catalog.RefreshAsync(first.EndpointId, ct);
            await RejectBothAsync("native busy without Mango execution");
            foreach (var suffix in new[] { ".status-unknown", ".status-malformed", ".status-fail" })
            {
                await File.WriteAllTextAsync(configs[0] + suffix, "", ct);
                await RejectBothAsync("unknown or failed native status " + suffix);
                File.Delete(configs[0] + suffix);
            }
            catalog.RestoreUnsettled(first.EndpointId, first.Id);
            await catalog.RefreshAsync(first.EndpointId, ct);
            await RejectBothAsync("unsettled work");
            File.Delete(configs[0] + ".busy");
            await catalog.RefreshAsync(first.EndpointId, ct);
            Check(!catalog.HasUnsettled(first.Id), "explicit fresh idle observation settles the prior work");

            await File.WriteAllTextAsync(configs[0] + ".queued", "", ct);
            await catalog.RefreshAsync(first.EndpointId, ct);
            await RejectBothAsync("native queued work");
            File.Delete(configs[0] + ".queued");

            await File.WriteAllTextAsync(configs[0] + ".busy", "", ct);
            await catalog.RefreshAsync(first.EndpointId, ct);
            File.Delete(configs[0] + ".busy");
            await catalog.RefreshRoutingOccupancyAsync(Replacement().Model, ct);
            Check(catalog.View.Models.Single(m => m.Id == first.Id).Available,
                "routing a different target reobserves its cached busy resident victim");
            await File.WriteAllTextAsync(configs[0] + ".busy", "", ct);
            await catalog.RefreshAsync(first.EndpointId, ct);
            File.Delete(configs[0] + ".busy");
            await catalog.PreparePlacementAsync(Replacement(), _ => Task.CompletedTask, ct);
            Check(catalog.View.Models.Single(m => m.Id == first.Id).Instance is null &&
                catalog.View.Models.Single(m => m.Id == second.Id).Available,
                "different target swaps after fresh resident idle proof without resident demand");

            await File.WriteAllTextAsync(configs[1] + ".busy", "", ct);
            await catalog.RefreshAsync(second.EndpointId, ct);
            File.Delete(configs[1] + ".busy");
            await catalog.ManageAsync(second.Id, false, ct);
            Check(catalog.View.Models.Single(m => m.Id == second.Id).Instance is null,
                "manual unload reobserves a settled cached busy resident");
            CheckNoUnloadCalls();
            CheckWorkers(0);
        }

        ResourceObservation CheckWorkers(int loaded)
        {
            var snapshot = catalog.ResourceView;
            var observation = windows.Sample(snapshot, clock.GetUtcNow());
            if (!(observation.WorkerAttribution && observation.Workers.Count == 3 &&
                observation.Workers.Values.Count(worker => worker.Processes.Length > 0) == loaded))
                throw new Exception("All three Basalt profiles must have exact attribution across cold, startup, swap and release.");
            foreach (var current in snapshot.Endpoints)
                if (!observation.Workers[current.Id].Processes.SequenceEqual(current.ExactProcessIds!.Order()))
                    throw new Exception("Attributed workers must match the complete owned job PID set.");
            return observation;
        }

        void CheckSettling(ResourceObservation observation) => Check(observation.ExternalCpu is null && observation.ExternalGpu is null,
            "worker churn leaves external activity unknown until counters settle");

        void CheckNoUnloadCalls() => Check(configs.All(config => !File.Exists(config + ".unload-calls")),
            "zero unload HTTP calls, even with disk persistence configured and an indefinitely blocked endpoint");
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine(message);
    }
}
