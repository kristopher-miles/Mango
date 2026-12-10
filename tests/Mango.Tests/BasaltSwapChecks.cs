using System.Net;
using System.Net.Http.Json;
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
        var key = await File.ReadAllTextAsync(Arg("--api-key-file"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:" + Arg("--port"));
        await using var app = builder.Build();
        var loaded = true;
        app.MapGet("/health", () => new { service = "basalt", model = alias, loaded, max_context = 8192 });
        app.MapGet("/status", () => new { busy = false, queued = 0 });
        app.MapPost("/v1/unload", async (HttpContext context) =>
        {
            if (context.Request.Headers.Authorization != "Bearer " + key) { context.Response.StatusCode = 401; return; }
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            if (body.GetProperty("model").GetString() != alias) { context.Response.StatusCode = 400; return; }
            await File.WriteAllTextAsync(config + ".unloading", "authenticated unload");
            while (!File.Exists(config + ".finish")) await Task.Delay(10, context.RequestAborted);
            var mode = await File.ReadAllTextAsync(config + ".finish");
            if (mode == "error") { context.Response.StatusCode = 500; return; }
            if (mode == "invalid") { await context.Response.WriteAsync("{}"); return; }
            await File.WriteAllTextAsync(config + ".checkpoint", "current and parked checkpoints complete");
            loaded = false;
            // Deliberately no status string: merged status must be verified by its fields.
            await context.Response.WriteAsJsonAsync(new { service = "basalt", model = alias, loaded, loading = false });
        });
        await File.WriteAllTextAsync(config + ".started", "started");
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
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { models = new[] { new { alias, model = pack } } }), ct);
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
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {"model":"swap-b","messages":[{"role":"user","content":"hi"}],"max_tokens":1}
            """));
        using var request = await catalog.ReadInferenceAsync(InferenceOperation.Chat, context, ct);
        var placement = catalog.Placement(request.Shape, second.Id) ?? throw new Exception("No cold placement");
        var swap = catalog.PreparePlacementAsync(placement, _ => Task.CompletedTask, ct);
        await WaitFile(configs[0] + ".unloading", ct);
        Check(!swap.IsCompleted && !File.Exists(configs[1] + ".started") &&
            oldPid.HasValue && System.Diagnostics.Process.GetProcessById(oldPid.Value) is { HasExited: false },
            "swap waits for checkpoints with the old job alive and the next model stopped");
        await File.WriteAllTextAsync(configs[0] + ".finish", "ok", ct);
        await swap;
        Check(File.Exists(configs[0] + ".checkpoint") && catalog.View.Models.Single(m => m.Id == first.Id).Instance is null &&
            catalog.View.Endpoints.Single(e => e.Id == first.EndpointId).OwnedProcessId is null &&
            catalog.View.Models.Single(m => m.Id == second.Id).Instance is not null,
            "checkpoint completed, old ownership released, replacement loaded");

        foreach (var mode in new[] { "error", "invalid" })
        {
            await File.WriteAllTextAsync(configs[1] + ".finish", mode, ct);
            try { await catalog.ManageAsync(second.Id, false, ct); throw new Exception("Unload failure accepted"); }
            catch (ProviderFailure error) { Check(error.Message.Contains("checkpoint preservation is unverified"), "unload failure is explicit: " + mode); }
            Check(catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId.HasValue,
                "failed graceful unload retains ownership");
        }
        File.Delete(configs[1] + ".finish");
        File.Delete(configs[1] + ".unloading");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hung = catalog.ManageAsync(second.Id, false, cancel.Token);
        await WaitFile(configs[1] + ".unloading", ct);
        cancel.Cancel();
        try { await hung; throw new Exception("Canceled unload accepted"); }
        catch (OperationCanceledException) { }
        await catalog.RefreshAsync(second.EndpointId, ct);
        Check(catalog.View.Endpoints.Single(e => e.Id == second.EndpointId).OwnedProcessId is null,
            "cancellation force-stops a hung unload and clears ownership");
        // A killed HTTP connection can leave the fixture port in Windows TIME_WAIT.
        using var freshPort = new TcpListener(IPAddress.Loopback, 0);
        freshPort.Start();
        var portAfterCancel = ((IPEndPoint)freshPort.LocalEndpoint).Port;
        freshPort.Stop();
        await catalog.ConfigureAsync(new(second.EndpointId, ProviderProfile.Basalt, ProviderMode.Managed,
            $"http://127.0.0.1:{portAfterCancel}", null, false, executable, configs[1]), ct);
        await catalog.ManageAsync(second.Id, true, ct);
        File.Delete(configs[1] + ".unloading");
        await catalog.ReleaseManagedAsync(ct, includeYolo: true);
        Check(!File.Exists(configs[1] + ".unloading"), "safety release bypasses graceful checkpoint wait");
        Console.WriteLine("Basalt swap checks passed.");
    }

    private static async Task WaitFile(string path, CancellationToken ct)
    {
        while (!File.Exists(path)) await Task.Delay(10, ct);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine(message);
    }
}
