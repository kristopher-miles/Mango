using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mango.Providers;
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
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(config));
        var alias = json.RootElement.GetProperty("models")[0].GetProperty("alias").GetString()!;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:" + Arg("--port"));
        await using var app = builder.Build();
        app.MapGet("/health", () => new { service = "basalt", model = alias, loaded = true, max_context = 8192 });
        app.MapGet("/status", () => new { busy = false, queued = 0 });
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
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var directory = Directory.CreateDirectory(Path.Combine(root, "basalt-swap")).FullName;
        var executable = Path.Combine(AppContext.BaseDirectory, "basalt.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Mango.Tests.exe"), executable, true);
        await using var catalog = new ProviderCatalog(directory);
        await catalog.InitializeAsync();
        var configs = new List<string>();
        foreach (var alias in new[] { "swap-a", "swap-b" })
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
        await catalog.ManageAsync(first.Id, true, ct);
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
        // A killed HTTP connection can leave the fixture port in Windows TIME_WAIT.
        using var freshPort = new TcpListener(IPAddress.Loopback, 0);
        freshPort.Start();
        var portAfterUnload = ((IPEndPoint)freshPort.LocalEndpoint).Port;
        freshPort.Stop();
        await catalog.ConfigureAsync(new(second.EndpointId, ProviderProfile.Basalt, ProviderMode.Managed,
            $"http://127.0.0.1:{portAfterUnload}", null, false, executable, configs[1]), ct);
        await catalog.ManageAsync(second.Id, true, ct);
        var release = await catalog.ReleaseManagedAsync(ct, includeYolo: true);
        Check(release.Error is null && catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId is null,
            "safety release still stops the owned job");
        CheckNoUnloadCalls();
        Console.WriteLine("Basalt swap checks passed.");

        void CheckNoUnloadCalls() => Check(configs.All(config => !File.Exists(config + ".unload-calls")),
            "zero unload HTTP calls, even with disk persistence configured and an indefinitely blocked endpoint");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine(message);
    }
}
