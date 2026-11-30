using System.Net;
using System.Text.Json;
using Mango.Peers;
using Mango.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

internal static class ServedContextChecks
{
    public static async Task RunAsync(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "served-context")).FullName;
        var loaded = false;
        int? context = 200000;
        var version = "fixture-1";
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var native = builder.Build();
        native.MapGet("/api/v1/models", () => new { version, models = new[] { new
        {
            key = "context-fixture", type = "llm", size_bytes = 1024, max_context_length = 1000000,
            loaded_instances = loaded ? new[] { new { id = "actual", config = new { context_length = context, parallel = 1 } } } : []
        } } });
        native.MapPost("/api/v1/models/load", () => { loaded = true; return Microsoft.AspNetCore.Http.Results.Ok(); });
        native.MapPost("/api/v1/models/unload", () => { loaded = false; return Microsoft.AspNetCore.Http.Results.Ok(); });
        await native.StartAsync();
        Guid endpointId;
        string deployment;
        await using (var providers = new ProviderCatalog(directory))
        {
            await providers.InitializeAsync();
            var endpoint = await providers.ConfigureAsync(new(null, ProviderProfile.Generic, ProviderMode.Managed,
                native.Urls.Single(), null, false, null, null), default);
            endpointId = endpoint.Id;
            deployment = providers.View.Models.Single().Id;
            Check(providers.View.Models.Single().Context is null, "first cold discovery does not assume architectural context");
            await providers.ManageAsync(deployment, true, default);
            Check(providers.View.Models.Single().Context == 200000, "first profiling/serving load records actual context");
            await providers.ManageAsync(deployment, false, default);
            Check(providers.View.Models.Single().Context == 200000, "unload retains served context");
        }
        await using (var providers = new ProviderCatalog(directory))
        {
            await providers.InitializeAsync();
            await providers.RefreshAsync(endpointId, default);
            Check(providers.View.Models.Single() is { Context: 200000, Instance: null }, "cold restart restores matching context");
            context = 64000;
            await providers.ManageAsync(deployment, true, default);
            await providers.ManageAsync(deployment, false, default);
            Check(providers.View.Models.Single().Context == 64000, "reload replaces previous effective limit");
            var model = providers.View.Models.Single();
            await providers.EditAsync(new(model.Id, "renamed", [], null, null, null, null, model.Options.Revision), default);
            Check(providers.View.Models.Single().Context == 64000, "alias changes preserve deployment context");
            model = providers.View.Models.Single();
            await providers.SetYoloAsync(model.Id, new(true, model.Options.Revision), default);
            Check(providers.View.Models.Single().Context is null, "material load policy change invalidates capacity immediately");
            model = providers.View.Models.Single();
            await providers.SetYoloAsync(model.Id, new(false, model.Options.Revision), default);
            Check(providers.View.Models.Single().Context is null, "reverting load policy cannot resurrect capacity");
            await providers.ManageAsync(deployment, true, default);
            await providers.ManageAsync(deployment, false, default);
            version = "fixture-2";
            await providers.RefreshAsync(endpointId, default);
            Check(providers.View.Models.Single().Context is null, "provider version mismatch invalidates saved capacity");
            version = "fixture-1";
            await providers.RefreshAsync(endpointId, default);
            Check(providers.View.Models.Single().Context is null, "reverting metadata cannot resurrect invalidated capacity");
            await providers.ManageAsync(deployment, true, default);
            context = null;
            await providers.RefreshAsync(endpointId, default);
            await providers.ManageAsync(deployment, false, default);
            Check(providers.View.Models.Single().Context is null, "unknown loaded context clears previous observation");
        }
        var text = new ObservedDeployment("text", "text", null, "1", ["text"], ["text"], [InferenceOperation.Chat],
            200000, LimitSource.Reported, true, false, null, null, null, "text", LocallyAvailable: true,
            EffectiveAlias: "pool");
        var vision = text with { Id = "vision", Inputs = ["image", "text"], Context = 32000 };
        var row = JsonSerializer.SerializeToElement(PeerNetwork.DescribeModel("pool", [text, vision]), PeerNetwork.Json);
        Check(row.GetProperty("context_size").GetInt32() == 200000, "cold pooled alias advertises known served context without benchmark qualification");
        Check(row.GetProperty("context_size_by_input").GetProperty("image").GetInt32() == 32000,
            "vision capacity is grounded in the vision deployment");
        row = JsonSerializer.SerializeToElement(PeerNetwork.DescribeModel("pool", [text with { Context = null }]), PeerNetwork.Json);
        Check(!row.TryGetProperty("context_size", out _), "unknown context stays unknown");
        Console.WriteLine("Served context checks passed.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
