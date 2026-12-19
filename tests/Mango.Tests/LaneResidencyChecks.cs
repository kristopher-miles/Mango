using System.Net;
using Mango.Host;
using Mango.Providers;
using Mango.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Text.Json;

internal static class LaneResidencyChecks
{
    public static async Task RunAsync(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "lanes")).FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor, BenchmarkPolicy = BenchmarkPolicy.Never });
        const long GiB = 1024L * 1024 * 1024;
        ResourceObservation Sample() => new(DateTimeOffset.UtcNow, 16 * GiB, GiB, 0, 0, [], "fixture", [], true, null);
        using var resources = new ResourceProtection(directory, settings, (_, _) => Sample(),
            () => ((ulong)(16 * GiB), (ulong)GiB));
        await resources.InitializeAsync();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var fixture = builder.Build();
        var loaded = new Dictionary<string, string>();
        var unloaded = new List<string>();
        var busy = new HashSet<string>();
        string[] keys = ["primary-a", "secondary-a", "primary-b", "secondary-b"];
        string Lane(string key) => key.Split('-')[0];
        fixture.MapGet("/api/v1/models", () => Results.Json(new
        {
            max_loaded_models = 2,
            models = keys.Select(key => new
            {
                key, type = "llm", residency_lane = Lane(key), max_context_length = 4096,
                size_bytes = key == "secondary-a" ? 10 : 1000000,
                loaded_instances = loaded.TryGetValue(key, out var id)
                    ? new[] { new { id, busy = busy.Contains(key), config = new { context_length = 4096, parallel = 1 } } } : []
            }).ToArray()
        }));
        fixture.MapPost("/api/v1/models/load", (JsonElement body) =>
        {
            var key = body.GetProperty("model").GetString()!;
            if (loaded.Count >= 2 || loaded.Keys.Any(other => Lane(other) == Lane(key))) return Results.Conflict();
            loaded[key] = key + "-instance";
            return Results.Json(new { instance_id = loaded[key] });
        });
        fixture.MapPost("/api/v1/models/unload", (JsonElement body) =>
        {
            var id = body.GetProperty("instance_id").GetString();
            var key = loaded.Single(row => row.Value == id).Key;
            if (busy.Contains(key)) return Results.Conflict();
            unloaded.Add(key);
            loaded.Remove(key);
            return Results.Json(new { instance_id = id });
        });
        await fixture.StartAsync();
        await using var catalog = new ProviderCatalog(directory, resources);
        await catalog.InitializeAsync();
        var endpoint = await catalog.ConfigureAsync(new(null, ProviderProfile.Generic, ProviderMode.Managed,
            fixture.Urls.Single(), null, false, null, null), default);
        resources.ApplyObservation(Sample());
        Deployment Model(string key) => catalog.View.Models.Single(model => model.Model.NativeId == key);
        InferenceShape Shape(string key) => new(key, InferenceOperation.Chat, ["text"], false, false, 1, 0, 0, 1, 1, null, null);
        async Task Place(string key)
        {
            var placement = catalog.Placement(Shape(key), Model(key).Id) ?? throw new Exception("Missing lane placement");
            await catalog.PreparePlacementAsync(placement, _ => Task.CompletedTask, default);
        }
        await Place("primary-a");
        busy.Add("primary-a");
        await catalog.RefreshAsync(endpoint.Id, default);
        using (var active = resources.TryAdmit(Model("primary-a"), catalog.View.Endpoints.Single(),
            new(InferenceOperation.Chat, 1), ResourceWork.Execute).Require())
        {
            await Place("secondary-a");
            active.Complete();
        }
        Check(loaded.Count == 2 && unloaded.Count == 0, "unknown memory cold load preserves busy other lane");
        Check(!catalog.WouldDisplace(catalog.Placement(Shape("primary-a"), Model("primary-a").Id)!), "warm request does not displace");
        try { await Place("primary-b"); throw new Exception("Busy lane replaced"); }
        catch (ProviderFailure error) when (error.CapacityWait) { }
        Check(unloaded.Count == 0, "same-lane active work is protected");
        busy.Clear();
        await catalog.RefreshAsync(endpoint.Id, default);
        await Place("primary-b");
        Check(unloaded.SequenceEqual(["primary-a"]) && loaded.ContainsKey("secondary-a"), "full capacity replaces only same lane even when other victim is smaller");
        await Place("secondary-b");
        Check(unloaded.SequenceEqual(["primary-a", "secondary-a"]) && loaded.ContainsKey("primary-b"), "reverse lane replacement preserves primary");
        var view = catalog.View;
        var target = Model("primary-a");
        Check(ProviderCatalog.UsesProviderLanes(view, target), "explicit lanes qualify");
        Check(!ProviderCatalog.UsesProviderLanes(view, target with { Model = target.Model with { ResidencyLane = null } }), "unannotated target retains ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view with { Models = view.Models.Select(model => model.Id == Model("secondary-b").Id
            ? model with { Model = model.Model with { ResidencyLane = null } } : model).ToArray() }, target), "mixed annotations retain ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view with { Models = view.Models.Select(model => model.Id == Model("secondary-b").Id
            ? model with { EndpointId = Guid.NewGuid() } : model).ToArray() }, target), "mixed endpoints retain ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view, target with { Options = target.Options with { Yolo = true } }), "mode switches retain ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view with { Endpoints = view.Endpoints.Select(owner => owner with { Profile = ProviderProfile.Strata }).ToArray() }, target), "exclusive endpoints retain ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view with { Endpoints = view.Endpoints.Select(owner => owner with { MaxLoadedModels = null }).ToArray() }, target), "missing capacity retains ordinary checks");
        Check(!ProviderCatalog.UsesProviderLanes(view with { Endpoints = view.Endpoints.Select(owner => owner with { Mode = ProviderMode.Attached }).ToArray() }, target), "attached endpoints retain ordinary checks");
        var ordinary = resources.TryAdmit(target, catalog.View.Endpoints.Single(), new(InferenceOperation.Chat, 1), ResourceWork.Load, additionalLoad: true);
        Check(ordinary.MemoryWait, "ordinary additional-load reservation still requires evidence");
        Console.WriteLine("Provider residency lane cold loads, bidirectional swaps, warm requests and busy work checks passed.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
