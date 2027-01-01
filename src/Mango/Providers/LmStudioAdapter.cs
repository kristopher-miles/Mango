using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mango.Providers;

internal sealed class LmStudioAdapter(HttpClient http, ProviderEndpoint endpoint,
    Func<Uri, CancellationToken, Task<LmStudioDevices?>>? inspectDevices = null,
    Func<Uri, string, int?, CancellationToken, Task>? loadLocal = null) : ProviderAdapter(http, endpoint)
{
    internal bool Generic => Endpoint.Profile == ProviderProfile.Generic;
    public override bool TransparentInference => Generic;
    public override bool RejectsConflictsBeforeInference => Generic;
    private readonly HashSet<string> deviceAwareKeys = new(StringComparer.Ordinal);
    private LmStudioDevices? deviceInventory;

    public override void Prepare(InferenceOperation operation, JsonObject payload)
    {
        if (!Generic && operation == InferenceOperation.Chat && payload["max_completion_tokens"] is not null)
            throw new ProviderFailure(422, Generic ? "Use max_tokens to limit output on the generic profile."
                : "Use max_tokens to limit output on this LM Studio profile.");
    }

    public override async Task<ProviderInventory> InspectAsync(CancellationToken cancellation)
    {
        var result = await ReadInventoryAsync(cancellation);
        var version = result.Text("version");
        var models = new List<ProviderModel>();
        foreach (var row in result.Get("models").Items().Take(ProviderLimits.MaxModels))
        {
            if (row.Text("key") is not { Length: > 0 } key)
                continue;
            var capabilities = row.Get("capabilities");
            var type = row.Text("type");
            var variant = row.Text("selected_variant") ?? row.Get("quantization").Text("name") ?? row.Text("format");
            var input = Generic && type == "transcription" ? new[] { "audio" } :
                capabilities.IsTrue("vision") || row.IsTrue("has_vision_adapter") ? ["image", "text"] : ["text"];
            if (Generic)
            {
                var reportedInputs = row.Get("input_modalities").Strings();
                if (reportedInputs.Length == 0) reportedInputs = row.Get("architecture").Get("input_modalities").Strings();
                if (reportedInputs.Length != 0 && reportedInputs.All(value => value is "text" or "image" or "audio" or "video"))
                    input = reportedInputs;
                else if (capabilities.Strings().Contains("vision")) input = ["image", "text"];
            }
            var instances = row.Get("loaded_instances").Items().Where(instance => instance.Text("id") is { Length: > 0 })
                .Select(instance =>
                {
                    var config = instance.Get("config");
                    var id = instance.Text("id")!;
                    var slots = config.Number("parallel");
                    var active = Generic ? ActiveRequests(instance) : null;
                    var configuration = ProviderIdentity.Hash(Endpoint.Id.ToString("N"), key, version, variant,
                        row.Long("size_bytes")?.ToString(), config.ValueKind == JsonValueKind.Undefined ? null : config.GetRawText());
                    return new ProviderInstance(id, config.Number("context_length") ?? (Generic ? config.Number("context_size") : null),
                        slots is >= 1 and <= ProviderLimits.MaxSlots ? slots : null,
                        ProviderIdentity.Hash(Endpoint.Id.ToString("N"), key, id, version, variant,
                            config.ValueKind == JsonValueKind.Undefined ? null : config.GetRawText()),
                        Busy: Generic && (instance.IsTrue("busy") || active > 0),
                        ConfigurationFingerprint: configuration)
                    {
                        ActiveRequests = active,
                        ConfirmedIdle = Generic && IsExplicitlyIdle(instance)
                    };
                }).ToArray();
            var (outputs, operations) = type switch
            {
                "llm" => (new[] { "text" }, new[] { InferenceOperation.Chat }),
                "embedding" => (["embedding"], [InferenceOperation.Embeddings]),
                "decision" => (["decisions"], [InferenceOperation.SystemOne]),
                "image" when Generic => (["image"], [InferenceOperation.Images]),
                "transcription" when Generic => (["text"], [InferenceOperation.Transcription]),
                "speech" when Generic => (["audio"], [InferenceOperation.Speech]),
                _ => (Array.Empty<string>(), Array.Empty<InferenceOperation>())
            };
            models.Add(Model(key, row.Text("display_name") ?? key, variant,
                input, outputs, operations, instances, row.Number("max_context_length"),
                tools: capabilities.IsTrue("trained_for_tool_use") || Generic &&
                    (row.IsTrue("client_tools") || row.IsTrue("supports_tools") || capabilities.IsTrue("client_tools") ||
                     capabilities.IsTrue("tools") || capabilities.Strings().Contains("tools")),
                structured: type == "llm" && (!Generic || capabilities.IsTrue("structured_output")),
                dimensions: row.Number("embedding_dimensions"), encodings: type == "embedding" ? ["float"] : [],
                artifactBytes: row.Long("size_bytes"), format: row.Text("format"),
                mediaTokensPerItem: Generic ? row.Number("media_tokens_per_item") : null) with
            {
                ReasoningEfforts = ReportedEfforts(row),
                ServingUnavailable = Generic && row.Get("serving_available").ValueKind == JsonValueKind.False
                    ? row.Text("serving_unavailable_reason") ?? "The provider cannot currently serve this model." : null,
                ResidencyLane = Generic ? row.Text("residency_lane") : null,
                NativeLoadPeak = Generic ? ReadLoadPeak(row.Get("load_peak_bytes")) : null,
                NativePeakContext = Generic ? row.Get("load_peak_bytes").Number("context_length") : null
            });
        }
        var devices = Generic ? null : await (inspectDevices ?? LmStudioDevices.InspectAsync)(new Uri(Endpoint.Address), cancellation);
        Volatile.Write(ref deviceInventory, devices);
        var inventory = Generic ? models.ToArray() : models.GroupBy(model => model.NativeId, StringComparer.Ordinal)
            .SelectMany(group => ResolveDevices(group.ToArray(), devices)).Take(ProviderLimits.MaxModels).ToArray();
        return new(version, inventory, Managed, Managed, false,
            MaxLoadedModels: Generic ? result.Number("max_loaded_models") : null,
            LoadsSettled: Generic && result.IsTrue("loads_settled"));
    }

    private static Mango.Resources.LoadPeak? ReadLoadPeak(JsonElement peak)
    {
        if (peak.ValueKind != JsonValueKind.Object) return null;
        var ram = peak.Long("ram");
        var devices = new Dictionary<string, long>(StringComparer.Ordinal);
        if (peak.Get("devices") is { ValueKind: JsonValueKind.Object } values)
            foreach (var value in values.EnumerateObject())
            {
                if (devices.Count >= 32 || value.Name.Length is 0 or > 64 || value.Value.ValueKind != JsonValueKind.Number ||
                    !value.Value.TryGetInt64(out var bytes) || bytes < 0 || !devices.TryAdd(value.Name, bytes)) return null;
            }
        return new(ram is >= 0 ? ram : null, devices);
    }

    private ProviderModel[] ResolveDevices(ProviderModel[] rows, LmStudioDevices? devices)
    {
        var key = rows[0].NativeId;
        var copies = devices?.Downloaded.Items().Where(item => item.Text("modelKey") == key)
            .GroupBy(devices.Device, StringComparer.Ordinal).ToArray() ?? [];
        if (devices is null || copies.Length == 0 || rows.Length > copies.Sum(group => group.Count()))
        {
            var model = rows.FirstOrDefault(item => item.Instances.Length > 0) ?? rows[0];
            return rows.Length > 1 || deviceAwareKeys.Contains(key)
                ? [model with { AmbiguousInstance = true, Instances = [], SupportsLoad = false, SupportsUnload = false }]
                : [model];
        }

        var loaded = devices.Loaded.Items().Where(item => item.Text("modelKey") == key).ToArray();
        var identifierCounts = devices.Loaded.Items().ToLookup(item => item.Text("identifier"), StringComparer.Ordinal);
        if (copies.Length > 1 || copies.Any(copy => copy.Key is not null)) deviceAwareKeys.Add(key);
        var instances = rows.SelectMany(row => row.Instances).ToLookup(instance => instance.Id, StringComparer.Ordinal);
        return copies.Select(copy =>
        {
            var remote = copy.Key is { Length: > 0 };
            var onDevice = loaded.Where(item => devices.Device(item) == copy.Key).ToArray();
            var downloaded = copy.First();
            var path = !remote && deviceAwareKeys.Contains(key) && copy.Count() == 1 &&
                downloaded.Text("path") is { Length: > 0 and <= 4096 } exact && !exact.Any(char.IsControl) ? exact : null;
            var known = onDevice.Where(item => path is null || item.Text("path") == path)
                .SelectMany(item =>
                {
                    var id = item.Text("identifier");
                    if (id is null || !CanAddress(devices, identifierCounts[id], key, path is not null && id == key))
                        return [];
                    if (identifierCounts[id].Count() == 1)
                        return instances[id].Take(1);
                    // LM Studio addresses the exact local copy by its native name. REST metadata must agree.
                    var sameName = instances[id].Distinct().Take(2).ToArray();
                    return sameName.Length == 1 ? sameName : [];
                }).DistinctBy(item => item.Id).ToArray();
            var matching = rows.Where(row => row.ArtifactBytes == downloaded.Long("sizeBytes") && row.Format == downloaded.Text("format"));
            var model = rows.FirstOrDefault(row => row.Instances.Any(item => known.Contains(item))) ?? matching.FirstOrDefault() ?? rows[0];
            return model with
            {
                Id = DeviceModelId(key, copy.Key),
                Instances = known, Origin = remote ? ModelOrigin.LmLink : ModelOrigin.Local,
                SourceDevice = remote ? devices.Name(copy.Key!) : null,
                LocalLoadPath = path,
                PreparedConfiguration = path is not null
                    ? ProviderIdentity.Hash(path, downloaded.Long("sizeBytes")?.ToString(), downloaded.Text("format")) : null,
                SupportsLoad = !remote && (path is not null || !deviceAwareKeys.Contains(key) && rows.Length == 1 &&
                    copies.Length == 1 && copy.Count() == 1) && onDevice.Length == known.Length,
                SupportsUnload = !remote && onDevice.Length == known.Length &&
                    onDevice.All(item => identifierCounts[item.Text("identifier")].Count() == 1),
                AmbiguousInstance = known.Length == 0 && onDevice.Length != 0
            };
        }).ToArray();
    }

    private string DeviceModelId(string key, string? device) => device is null ? ProviderIdentity.Model(Endpoint.Id, key)
        : ProviderIdentity.Hash(Endpoint.Id.ToString("N"), key, device);

    private async Task<LmStudioDevices?> CurrentInstancesAsync(CancellationToken cancellation)
    {
        if (Volatile.Read(ref deviceInventory) is not { } inventory) return null;
        var loaded = inspectDevices is null ? await LmStudioDevices.ReadLoadedAsync(cancellation)
            : (await inspectDevices(new Uri(Endpoint.Address), cancellation))?.Loaded ?? default;
        return loaded.ValueKind == JsonValueKind.Array ? inventory with { Loaded = loaded } : null;
    }

    public override async Task ConfirmDeploymentAsync(InferenceOperation operation, ProviderModel model, ProviderInstance instance,
        CancellationToken cancellation)
    {
        if (Generic)
        {
            var inventory = await InspectAsync(cancellation);
            if (!inventory.Models.Any(item => item.NativeId == model.NativeId && item.Instances.Any(live =>
                    live.Id == instance.Id && live.ResourceFingerprint == instance.ResourceFingerprint)))
                throw new ProviderFailure(409, "The native provider retired or replaced the loaded instance.",
                    code: "generic_instance_retired");
            return;
        }
        if (model.Origin is null || model is { Origin: ModelOrigin.Local, SupportsLoad: true, LocalLoadPath: null }) return;
        VerifyDevice(await CurrentInstancesAsync(cancellation), model, instance.Id, forUnload: false);
    }

    private void VerifyDevice(LmStudioDevices? current, ProviderModel model, string id, bool forUnload)
    {
        var matches = current?.Loaded.Items().Where(item => item.Text("identifier") == id).ToArray() ?? [];
        var exactLocal = !forUnload && model.LocalLoadPath is not null && id == model.NativeId;
        if (current is null || !CanAddress(current, matches, model.NativeId, exactLocal) || !matches.Any(item =>
                item.Text("modelKey") == model.NativeId && DeviceModelId(model.NativeId, current.Device(item)) == model.Id &&
                (model.LocalLoadPath is null || item.Text("path") == model.LocalLoadPath)))
            throw new ProviderFailure(503, forUnload
                ? "LM Studio could not identify the local instance uniquely for unload."
                : "LM Studio could not confirm the loaded instance on its expected device.");
    }

    private static bool CanAddress(LmStudioDevices devices, IEnumerable<JsonElement> matches, string key, bool exactLocal) =>
        matches.Count() == 1 || exactLocal && matches.All(item => item.Text("modelKey") == key) &&
            matches.Count(item => devices.Device(item) is null) == 1;

    public override async Task<bool?> CheckIdleAsync(ProviderModel model, CancellationToken cancellation)
    {
        if (!Generic)
        {
            if (model.Origin is null || await CurrentInstancesAsync(cancellation) is not { } current) return null;
            var onDevice = current.Loaded.Items().Where(item => item.Text("modelKey") == model.NativeId &&
                DeviceModelId(model.NativeId, current.Device(item)) == model.Id).ToArray();
            if (onDevice.Any(item => item.Text("status") is "generating" || item.Number("queued") > 0)) return false;
            return onDevice.All(item => item.Text("status") == "idle") ? true : null;
        }
        var result = await ReadInventoryAsync(cancellation);
        var instances = result.Get("models").Items().SingleOrDefault(row => row.Text("key") == model.NativeId)
            .Get("loaded_instances").Items().ToArray();
        if (instances.Any(instance => instance.IsTrue("busy") || ActiveRequests(instance) > 0))
            return false;
        return instances.All(IsExplicitlyIdle) ? true : null;
    }

    private static bool IsExplicitlyIdle(JsonElement instance) =>
        instance.Get("busy").ValueKind == JsonValueKind.False && ActiveRequests(instance) is null or 0;

    private static int? ActiveRequests(JsonElement instance) =>
        instance.Get("active_requests") is { ValueKind: JsonValueKind.Number } count &&
        count.TryGetInt32(out var value) && value is >= 0 and <= ProviderLimits.MaxSlots ? value : null;

    private async Task<JsonElement> ReadInventoryAsync(CancellationToken cancellation)
    {
        var result = await JsonAsync("/api/v1/models", cancellation);
        var rows = result.Get("models");
        if (rows.ValueKind != JsonValueKind.Array)
            throw new ProviderFailure(502, Generic ? "The generic provider must return a models array from /api/v1/models."
                : "This endpoint did not return the LM Studio native model list.");
        if (!Generic)
            return result;

        if (rows.GetArrayLength() > ProviderLimits.MaxModels ||
            result.Get("max_loaded_models").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            result.Number("max_loaded_models") is not (> 0 and <= ProviderLimits.MaxModels))
            throw new ProviderFailure(502, "The generic provider returned an invalid model count or capacity.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            var key = row.Text("key");
            var instances = row.Get("loaded_instances");
            if (row.Get("residency_lane").ValueKind != JsonValueKind.Undefined &&
                (row.Get("residency_lane").ValueKind != JsonValueKind.String || !ProviderIdentity.ValidIdentifier(row.Text("residency_lane"))))
                throw new ProviderFailure(502, "Generic residency_lane must be a nonempty stable string of at most 512 characters without control characters.");
            if (row.Get("serving_available").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                throw new ProviderFailure(502, "Generic serving_available must be boolean when supplied.");
            if (row.Get("media_tokens_per_item").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                row.Number("media_tokens_per_item") is not (>= 1 and <= ProviderLimits.MaxContext))
                throw new ProviderFailure(502, "Generic media_tokens_per_item must be a positive bounded token count.");
            if (string.IsNullOrWhiteSpace(key) || !keys.Add(key) || string.IsNullOrWhiteSpace(row.Text("type")) ||
                instances.ValueKind != JsonValueKind.Array)
                throw new ProviderFailure(502, "Each generic model requires a unique key, a type, and a loaded_instances array.");
            foreach (var instance in instances.EnumerateArray())
            {
                var id = instance.Text("id");
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) ||
                    instance.Get("busy").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                    throw new ProviderFailure(502, "Generic inventory requires unique loaded instance IDs and boolean busy flags when supplied.");
                if (instance.Get("active_requests").ValueKind != JsonValueKind.Undefined &&
                    ActiveRequests(instance) is null)
                    throw new ProviderFailure(502, "Generic active_requests must be an integer from 0 to 128 when supplied.");
            }
        }
        return result;
    }

    public override async Task LoadAsync(ProviderModel model, int? context, CancellationToken cancellation)
    {
        if (!Managed || !model.SupportsLoad)
        {
            await base.LoadAsync(model, context, cancellation);
            return;
        }
        if (model.LocalLoadPath is { } localPath)
        {
            await (loadLocal ?? LmStudioDevices.LoadLocalAsync)(new Uri(Endpoint.Address), localPath, context, cancellation);
            var live = await CurrentInstancesAsync(cancellation);
            var instances = live?.Loaded.Items().Where(row => live.Device(row) is null && row.Text("modelKey") == model.NativeId &&
                row.Text("path") == localPath).ToArray() ?? [];
            if (live is null || instances.Length != 1 || instances[0].Text("identifier") is not { } id)
                throw new ProviderFailure(503, "LM Studio could not confirm the exact local model load.");
            VerifyDevice(live, model, id, forUnload: false);
            return;
        }
        var body = new Dictionary<string, object> { ["model"] = model.ManagementId, ["echo_load_config"] = true };
        if (context.HasValue)
            body["context_length"] = context.Value;
        try { await JsonAsync("/api/v1/models/load", cancellation, body, lifecycle: true, lmStudioLoad: !Generic); }
        catch (ProviderFailure error) when (Generic && error.Status == 409)
        {
            // The generic lifecycle contract rejects a full-capacity load before starting it.
            throw new ProviderFailure(409, error.Message, code: "load_rejected");
        }
    }

    public override async Task UnloadAsync(ProviderModel model, CancellationToken cancellation)
    {
        if (!Managed)
        {
            await base.UnloadAsync(model, cancellation);
            return;
        }
        foreach (var instance in model.Instances)
        {
            if (!Generic && !await InstanceStillLoadedAsync(model, instance, cancellation))
                continue;
            if (model.Origin == ModelOrigin.Local && (!model.SupportsLoad || model.LocalLoadPath is not null))
            {
                VerifyDevice(await CurrentInstancesAsync(cancellation), model, instance.Id, forUnload: true);
                // Panini embedding instances are exposed in HTTP inventory but require
                // the native local lifecycle control to release their allocations.
                if (!Generic && new Uri(Endpoint.Address).IsLoopback &&
                    model.Operations.SequenceEqual([InferenceOperation.Embeddings]))
                {
                    await LmStudioDevices.UnloadLocalAsync(instance.Id, cancellation);
                    if (await InstanceStillLoadedAsync(model, instance, cancellation))
                        throw new ProviderFailure(503, "LM Studio did not release the verified local embedding instance.");
                    continue;
                }
            }
            try
            {
                await JsonAsync("/api/v1/models/unload", cancellation, new { instance_id = instance.Id }, lifecycle: true);
            }
            catch (ProviderFailure) when (!Generic)
            {
                // LM Studio can finish an earlier unload between inventory and this request.
                // Only accept that outcome when fresh inventory proves the instance is gone.
                if (await InstanceStillLoadedAsync(model, instance, cancellation)) throw;
            }
        }
    }

    private async Task<bool> InstanceStillLoadedAsync(ProviderModel model, ProviderInstance instance,
        CancellationToken cancellation)
    {
        var inventory = await ReadInventoryAsync(cancellation);
        var matches = inventory.Get("models").Items()
            .Where(row => row.Get("loaded_instances").Items().Any(item => item.Text("id") == instance.Id)).ToArray();
        if (matches.Length == 0) return false;
        if (matches.Length != 1 || matches[0].Text("key") != model.NativeId)
            throw new ProviderFailure(503, "LM Studio could not confirm the instance belongs to the intended model.");
        return true;
    }
}
