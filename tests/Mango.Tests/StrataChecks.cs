using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mango.Host;
using Mango.Providers;
using Mango.Resources;

internal static class StrataChecks
{
    public static void CheckMedia()
    {
        using var vision = JsonDocument.Parse("""{"modalities":{"vision":true}}""");
        using var textOnly = JsonDocument.Parse("""{"modalities":{"vision":false}}""");
        Check(StrataAdapter.AllowsImages(vision.RootElement) && !StrataAdapter.AllowsImages(textOnly.RootElement) &&
            !StrataAdapter.AllowsImages(default), "Only positive runtime vision evidence enables images; text and unknown stay text-only.");
    }
    public static async Task CheckMediaRestartAsync(string directory)
    {
        using var http = new HttpClient();
        var endpoint = new ProviderEndpoint(Guid.NewGuid(), ProviderProfile.Strata, ProviderMode.Managed, "http://127.0.0.1:1", null, null, null);
        var first = new StrataAdapter(http, endpoint, directory, () => { });
        using var positive = JsonDocument.Parse("""{"modalities":{"vision":true}}""");
        using var negative = JsonDocument.Parse("""{"modalities":{"vision":false}}""");
        await first.RecordCapabilitiesAsync("prepared-digest", positive.RootElement, default);
        var restarted = new StrataAdapter(http, endpoint, directory, () => { });
        await restarted.ReadMediaEvidenceAsync(default);
        Check(restarted.HasImages("prepared-digest") && !restarted.HasImages("changed-digest"),
            "Authenticated capability evidence survives restart only for the identical prepared configuration.");
        await restarted.RecordCapabilitiesAsync("prepared-digest", negative.RootElement, default);
        var corrected = new StrataAdapter(http, endpoint, directory, () => { });
        await corrected.ReadMediaEvidenceAsync(default);
        Check(!corrected.HasImages("prepared-digest"), "Runtime text-only evidence corrects persisted vision discovery.");
        Check(!restarted.HasVideo("prepared-digest"), "Vision alone never enables video, even with an installed decoder.");
        using var nativeVideo = JsonDocument.Parse("""{"modalities":{"vision":false,"video":true}}""");
        await corrected.RecordCapabilitiesAsync("prepared-digest", nativeVideo.RootElement, default);
        var nativeRestart = new StrataAdapter(http, endpoint, directory, () => { });
        await nativeRestart.ReadMediaEvidenceAsync(default);
        Check(nativeRestart.HasVideo("prepared-digest") && !nativeRestart.HasImages("prepared-digest"), "Video and vision are learned and persisted independently.");
        await nativeRestart.RecordCapabilitiesAsync("prepared-digest", positive.RootElement, default);
        Check(!nativeRestart.HasVideo("prepared-digest") && nativeRestart.HasImages("prepared-digest"), "An authenticated vision-only runtime corrects prior video evidence.");
        foreach (var legacyValue in new[] { true, false })
        {
            var legacyEndpoint = endpoint with { Id = Guid.NewGuid() };
            var legacyDirectory = Path.Combine(directory, "strata", legacyEndpoint.Id.ToString("N"));
            Directory.CreateDirectory(legacyDirectory);
            await File.WriteAllTextAsync(Path.Combine(legacyDirectory, "vision-evidence.json"),
                JsonSerializer.Serialize(new Dictionary<string, bool> { ["legacy"] = legacyValue }));
            var migrated = new StrataAdapter(http, legacyEndpoint, directory, () => { });
            await migrated.ReadMediaEvidenceAsync(default);
            Check(migrated.HasImages("legacy") == legacyValue && !migrated.HasVideo("legacy") &&
                migrated.DiscoveryInputs("legacy").Contains("video"), "Both 0.0.32 vision booleans migrate without inventing or blocking native video.");
            Check(migrated.DiscoveryInputs("new-config").Length == 2, "Configuration changes rediscover both modalities.");
        }
        await using var catalog = new ProviderCatalog(directory);
        var status = new EndpointStatus(endpoint.Id, ProviderProfile.Strata, ProviderMode.Managed, endpoint.Address,
            null, null, null, true, null, null, null, true, true, false, null);
        var coldModel = new ProviderModel("cold", "native", "native", "test", null, ["text"], ["text"],
            [InferenceOperation.Chat], [], null, false, false, null, [], PreparedContext: 250000)
            { DiscoveryInputs = ["image", "video"] };
        var deployment = new Deployment(endpoint.Id, coldModel, new("test", [], null, null, null, null, 0), true, false, null);
        var viewField = typeof(ProviderCatalog).GetField("view", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        viewField.SetValue(catalog, new CatalogView([status], [deployment], null, null));
        foreach (var input in new[] { "image", "video" })
        {
            var shape = new InferenceShape("test", InferenceOperation.Chat, ["text", input], false, false, 10, 10, 16, 1, 1, null, null);
            Check(!catalog.UnsupportedInputs(shape, "cold"), "Unknown cold capabilities remain discoverable.");
            Check(catalog.Placement(shape, "cold") is not null, "A first cold media request may load an unknown managed profile to discover capabilities.");
            var loadedText = deployment with { Model = coldModel with { Instances = [new("native", 250000, 1, "fixture")] } };
            viewField.SetValue(catalog, new CatalogView([status], [loadedText], null, null));
            Check(catalog.UnsupportedInputs(shape, "cold"), "Loaded provider metadata authoritatively rejects unsupported inputs.");
            Check(catalog.Placement(shape, "cold") is null, "Loaded text-only metadata blocks media before inference submission.");
            viewField.SetValue(catalog, new CatalogView([status], [deployment], null, null));
        }
        Console.WriteLine("Strata capability restart, configuration invalidation and text-only correction passed.");
        Console.WriteLine("First cold image/video placement passes discovery; loaded text-only placement rejects media.");
    }
    public static async Task RunAsync(string directory)
    {
        var state = Directory.CreateDirectory(Path.Combine(directory, "strata-checks")).FullName;
        await using var catalog = new ProviderCatalog(state);
        await catalog.InitializeAsync();
        var update = new EndpointUpdate(null, ProviderProfile.Strata, ProviderMode.Managed, null, null, false, null, null,
            StrataControl: Path.Combine(state, "missing-control"));
        foreach (var invalid in new[]
        {
            update with { Mode = ProviderMode.Attached },
            update with { Address = "https://example.invalid" },
            update with { StrataControl = "relative" },
            update with { Token = "manual-credential" }
        })
        {
            try { await catalog.ConfigureAsync(invalid, CancellationToken.None); }
            catch (ProviderFailure error) when (error.Status == 400) { continue; }
            throw new InvalidOperationException("Strata accepted an invalid or unowned registration.");
        }

        var strata = await catalog.ConfigureAsync(update, CancellationToken.None);
        Check(strata.ExclusiveHost && !strata.CanLoad && strata.Error?.Contains("bundled Control") == true &&
            strata.NetworkProfile == ProviderProfile.Generic, "Missing Control stays visible and unlaunchable with a compatible peer profile.");
        var attached = strata with { Id = Guid.NewGuid(), Profile = ProviderProfile.Generic, Mode = ProviderMode.Attached };
        var instance = new ProviderInstance("attached", 4096, 1, "fixture");
        var model = new ProviderModel("fixture", "attached", "attached", "Attached", null, ["text"], ["text"],
            [InferenceOperation.Chat], [instance], null, false, false, null, []);
        var resident = new Deployment(attached.Id, model, new(null, [], null, null, null, null, 0), true, false, null);
        Check(ProviderCatalog.ExclusiveBlocker(new([strata, attached], [resident], null, null), strata)?.Contains("attached provider") == true,
            "A resident attached endpoint blocks Strata.");
        Check(ProviderCatalog.ExclusiveBlocker(new([strata with { HostReserved = true }, attached], [], null, null), attached) is not null,
            "Strata's reservation blocks another endpoint even before model readiness.");

        const long gib = 1024L * 1024 * 1024;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(state, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor, RamReserveMiB = 2048, ReducedReserveConsent = true });
        var observed = new ResourceObservation(DateTimeOffset.UtcNow, 64 * gib, 24 * gib, 0, 0, [], "fixture", [], true, null,
            FreeCommit: 3 * gib, ExclusiveEndpoint: strata.Id);
        using var resources = new ResourceProtection(state, settings, (_, _) => observed);
        await resources.InitializeAsync();
        resources.ApplyObservation(observed);
        Check(resources.Status.State == ContributionState.Contributor, "Commit headroom uses the confirmed Mango RAM reserve.");
        resources.ApplyObservation(observed with { FreeCommit = gib });
        Check(resources.Status.State == ContributionState.Contributor, "Low commit alone leaves Strata available.");

        Check(StrataAdapter.AllowsClientTools(default), "Cold Strata can route client tools before its template is loaded.");
        CheckMedia();
        using var compatible = JsonDocument.Parse("""{"chat_template_caps":{"supports_tools":true,"supports_tool_calls":true}}""");
        using var noToolHistory = JsonDocument.Parse("""{"chat_template_caps":{"supports_tools":true,"supports_tool_calls":false}}""");
        using var noDeclarations = JsonDocument.Parse("""{"chat_template_caps":{"supports_tools":false}}""");
        Check(StrataAdapter.AllowsClientTools(compatible.RootElement) && !StrataAdapter.AllowsClientTools(noToolHistory.RootElement) &&
            !StrataAdapter.AllowsClientTools(noDeclarations.RootElement), "An observed Strata template must support declarations and tool calls.");
        using var http = new HttpClient();
        var adapter = new StrataAdapter(http, new(strata.Id, ProviderProfile.Strata, ProviderMode.Managed,
            "http://127.0.0.1:1", null, null, null), state, () => { });
        var toolRequest = JsonNode.Parse("""{"strata_mcp":true,"tools":[{"type":"function","function":{"name":"lookup"}}]}""")!.AsObject();
        adapter.Prepare(InferenceOperation.Chat, toolRequest);
        Check(!toolRequest.ContainsKey("strata_mcp") && toolRequest["tools"] is JsonArray { Count: 1 },
            "Mango forwards client function declarations without enabling Strata-side MCP.");

        await CheckJobAsync();
        Console.WriteLine("Strata registration, host exclusivity, and Windows job checks passed.");
    }

    private static async Task CheckJobAsync()
    {
        using var job = new WindowsJob();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[] { typeof(WindowsJob).Assembly.Location, WindowsJob.StarterArgument, powerShell, "-NoProfile",
            "-Command", "$child = Start-Process -WindowStyle Hidden -PassThru -FilePath (Join-Path $PSHOME powershell.exe) -ArgumentList '-NoProfile','-Command','Start-Sleep 30'; $child.Id; $child.WaitForExit()" })
            start.ArgumentList.Add(argument);
        using var starter = Process.Start(start)!;
        job.Add(starter);
        Check(job.Processes() is [var pid] && pid == starter.Id, "The starter is held before launching Control.");
        await starter.StandardInput.BaseStream.WriteAsync(new byte[] { (byte)'1' }, timeout.Token);
        starter.StandardInput.Close();
        var childId = int.Parse((await starter.StandardOutput.ReadLineAsync(timeout.Token))!);
        using var child = Process.GetProcessById(childId);
        Check(job.Processes().Contains(childId), "Windows job includes a new process started by Control's descendant.");
        job.Terminate();
        await Task.WhenAll(starter.WaitForExitAsync(timeout.Token), child.WaitForExitAsync(timeout.Token));
        Check(job.Processes().Length == 0, "Windows job confirms release after termination.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
