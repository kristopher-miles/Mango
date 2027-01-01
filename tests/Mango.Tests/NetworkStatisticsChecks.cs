using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Mango.Host;
using Mango.Logging;
using Mango.Peers;
using Mango.Resources;

internal static partial class PeerChecks
{
    public static async Task CheckNetworkStatisticsAsync(string root)
    {
        await CheckActivityResourceSampleAsync(root);
        var clock = new PairingClock();
        var tailnet = await Tailnet.ReadAsync(CancellationToken.None);
        var address = tailnet.LocalAddresses.First();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
        const string native = "fixture-shared-exact-text";
        const string leftAlias = "writer-left";
        const string rightAlias = "writer-right";
        var calls = new ConcurrentDictionary<string, TaskCompletionSource<string>>();
        var holds = new ConcurrentDictionary<string, TaskCompletionSource>();
        var started = calls["s1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = holds["s1"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = await StartAliasProviderAsync(native, 2048, false, "fixture-image", calls, holds,
            usage: text => text == "s2" ? null : new { prompt_tokens = 11, completion_tokens = 7 });
        var leftDirectory = Path.Combine(root, "statistics-left");
        var leftPort = Port(address);
        await using var left = await Host.StartAsync(leftDirectory, tailnet, leftPort, time: clock);
        await using var right = await Host.StartAsync(Path.Combine(root, "statistics-right"), tailnet, Port(address), time: clock);
        var created = await Local(http, left, "network/create", new { name = "Statistics left", password = Password });
        await Local(http, right, "network/join", new JoinNetworkRequest("Statistics right", left.TailAddress,
            created.GetProperty("identity").GetProperty("id").GetGuid(), Password, BenchmarkPolicy.Never));
        var leftAdmin = await Unlock(http, left, Password);
        var rightAdmin = await Unlock(http, right, Password);
        await Register(left, leftAdmin, leftAlias, new() { ["text"] = 4 });
        await Register(right, rightAdmin, rightAlias, new());
        await Eventually(() => new[] { left, right }.All(host => host.Network.Snapshot.Records.Catalogs.Count(catalog =>
            catalog.Models.Any(model => model.ProviderIdentifiers?.Contains(native) == true)) == 2), "both deployments are visible");
        await Local(http, left, "providers/ratings", new { alias = leftAlias, ratings = new { text = 2 } }, leftAdmin, expected: 204);
        var key = (await Issue(http, right, rightAdmin, "Statistics client one")).GetProperty("secret").GetString();
        var secondKey = (await Issue(http, right, rightAdmin, "Statistics client two")).GetProperty("secret").GetString();
        var leftId = left.Network.Snapshot.Self!.Id;
        var rightId = right.Network.Snapshot.Self!.Id;

        var ratings = await Get("capabilities?modality=text", key);
        Check(ratings.GetProperty("models").EnumerateArray().Count() == 2 && Rating(ratings, native, "model") == 4 &&
            Rating(ratings, leftAlias, "alias") == 2, "exact names deduplicate across peers and alias ratings are independent");
        await Request(http, HttpMethod.Get, right.TailAddress + "/v1/network/capabilities?modality=image", key, expected: 403);
        await Request(http, HttpMethod.Get, right.TailAddress + "/v1/network/capacity", expected: 401);
        await Request(http, HttpMethod.Get, right.TailAddress + "/peer/statistics", expected: 401);
        await Request(http, HttpMethod.Get, right.TailAddress + "/v1/network/capacity?minimumRating=6", key, expected: 400);
        var first = await Get("capacity", key);
        Check(first.GetProperty("firstClassNodes").GetInt32() == 2 && first.GetProperty("openFirstClassNodes").GetInt32() == 2 &&
            Node(first, rightId).GetProperty("recentModels")[0].GetString() == rightAlias,
            "same-name automatic rating inheritance marks both contributors and the unrouted one uses its ranked fallback");
        var before = Node(await Local(http, right, "network/activity"), leftId);
        var epoch = before.GetProperty("counterEpoch").GetGuid();
        Check(epoch != Guid.Empty && before.GetProperty("completedRequests").GetInt64() == 0, "a new timeline has a counter baseline");
        Check((await Get("capacity?minimumRating=5", key)).GetProperty("firstClassNodes").GetInt32() == 0,
            "the requested first-class threshold is applied consistently across peers");

        Task<JsonElement> Chat(string? credential, string content) =>
            Request(http, HttpMethod.Post, right.TailAddress + "/v1/chat/completions", credential,
                new { model = leftAlias, messages = new[] { new { role = "user", content } } });
        var pending = Chat(key, "s1");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var live = Node(await Local(http, right, "network/activity"), leftId).GetProperty("requests")[0];
            Check(live.GetProperty("state").GetString() == "running" && live.GetProperty("keyName").GetString() == "Statistics client one",
                "the serving peer reports the authorizing name during inference");
        }
        finally { finish.TrySetResult(); }
        await pending;
        await Chat(key, "s2");
        await Chat(secondKey, "s3");
        var busy = await Get("capacity", key);
        var active = Node(busy, leftId);
        Check(busy.GetProperty("openFirstClassNodes").GetInt32() == 1 && active.GetProperty("clientsLast10Minutes").GetInt32() == 2 &&
            active.GetProperty("recentModels").EnumerateArray().Select(item => item.GetString()).SequenceEqual(new[] { leftAlias, leftAlias, leftAlias }) &&
            !active.TryGetProperty("firstClassRating", out _) && !active.TryGetProperty("requests", out _) &&
            !active.TryGetProperty("completedRequests", out _) && !busy.GetRawText().Contains("Statistics client"),
            "capacity counts distinct clients and returns the last three served aliases without scores or request details");
        var activity = await Local(http, right, "network/activity");
        var timeline = Node(activity, leftId);
        var paths = timeline.GetProperty("requests").EnumerateArray().ToArray();
        Check(paths.All(request => request.GetProperty("origin").GetGuid() == rightId &&
                request.EnumerateObject().All(field => field.Name is "id" or "origin" or "model" or "state" or "at" or
                    "promptTokens" or "outputTokens" or "keyName")) &&
            paths.Select(request => request.GetProperty("keyName").GetString()).Order().SequenceEqual(
                ["Statistics client one", "Statistics client one", "Statistics client two"]),
            "private completed paths add only the authorizing key name");
        Check(timeline.GetProperty("counterEpoch").GetGuid() == epoch && timeline.GetProperty("completedRequests").GetInt64() == 3 &&
            timeline.GetProperty("promptTokensTotal").GetInt64() == 22 && timeline.GetProperty("outputTokensTotal").GetInt64() == 14 &&
            timeline.GetProperty("promptTokensUnreported").GetInt64() == 1 && timeline.GetProperty("outputTokensUnreported").GetInt64() == 1 &&
            Node(activity, rightId).GetProperty("completedRequests").GetInt64() == 0,
            "serving counts results once, keeps observed usage distinct from missing usage, and leaves forwarded work off the ingress counters");

        clock.Now += TimeSpan.FromMinutes(5);
        var quiet = await Get("capacity", key);
        Check(quiet.GetProperty("openFirstClassNodes").GetInt32() == 2 && Node(quiet, leftId).GetProperty("clientsLast10Minutes").GetInt32() == 2,
            "the five-minute open window expires independently of the ten-minute client window");
        clock.Now += TimeSpan.FromMinutes(5);
        var expired = await Get("capacity", key);
        Check(Node(expired, leftId).GetProperty("clientsLast10Minutes").GetInt32() == 0 &&
            Node(expired, leftId).GetProperty("modelsLast10Minutes").GetArrayLength() == 0 &&
            Node(expired, leftId).GetProperty("recentModels").GetArrayLength() == 3,
            "expiry leaves the last three served models intact");
        Check(Node(await Local(http, right, "network/activity"), leftId).GetProperty("promptTokensTotal").GetInt64() == 22,
            "timeline totals do not fall when the rolling history expires");

        await Chat(secondKey, "after expiry");
        await left.DisposeAsync();
        var partial = await Get("capacity", key);
        Check(partial.GetProperty("nodes").GetArrayLength() == 1 && partial.GetProperty("missing")[0].GetProperty("id").GetGuid() == leftId,
            "an unavailable peer is listed as missing rather than idle");
        await using var restarted = await Host.StartAsync(leftDirectory, tailnet, leftPort, time: clock);
        var recovered = await Get("capacity", key);
        Check(Node(recovered, leftId).GetProperty("recentModels").GetArrayLength() == 3,
            "the restarted peer recovers its most recent served models from retained logs");
        var afterRestart = Node(await Local(http, right, "network/activity"), leftId);
        Check(afterRestart.GetProperty("requests").EnumerateArray().Single().GetProperty("keyName").GetString() == "Statistics client two",
            "retained paths preserve key names after restart");
        Check(afterRestart.GetProperty("counterEpoch").GetGuid() != epoch && afterRestart.GetProperty("completedRequests").GetInt64() == 0,
            "a restarted timeline starts a new epoch even when retained logs are available");
        await Local(http, restarted, "logs/settings", LogSettings(RequestLogMode.Off), await Unlock(http, restarted, Password));
        var withoutLogs = Node(await Get("capacity", key), leftId).GetProperty("recentModels");
        Check(withoutLogs.GetArrayLength() == 1 && withoutLogs[0].GetString() == leftAlias,
            "logging off uses rated model names even when earlier retained request history exists");
        Console.WriteLine("Network capacity, activity, and model rating checks passed.");

        async Task Register(Host host, string admin, string alias, Dictionary<string, int?> modelRatings)
        {
            var settings = (await Local(http, host, "settings")).GetProperty("settings").Deserialize<LocalSettings>(Json)!;
            await Local(http, host, "settings", new { settings = settings with { Role = LocalRole.Contributor } }, expected: 204);
            await Local(http, host, "providers", new { profile = "generic", mode = "attached", address = provider.Urls.Single() }, admin);
            var models = (await Local(http, host, "providers")).GetProperty("models");
            var model = models.EnumerateArray().Single(candidate => candidate.GetProperty("model").GetProperty("nativeId").GetString() == native);
            var ratings = modelRatings.Count > 0 ? modelRatings : model.GetProperty("options").GetProperty("ratings").Deserialize<Dictionary<string, int?>>(Json)!;
            await Local(http, host, "providers/models", new { id = model.GetProperty("id").GetString(), alias, ratings,
                revision = model.GetProperty("options").GetProperty("revision").GetInt64() }, admin, expected: 204);
        }

        Task<JsonElement> Get(string route, string? token) => Request(http, HttpMethod.Get, right.TailAddress + "/v1/network/" + route, token);
        static JsonElement Node(JsonElement result, Guid node) => result.GetProperty("nodes").EnumerateArray()
            .Single(value => value.GetProperty("id").GetGuid() == node);
        static int Rating(JsonElement result, string name, string kind) => result.GetProperty("models").EnumerateArray()
            .Single(value => value.GetProperty("name").GetString() == name && value.GetProperty("kind").GetString() == kind)
            .GetProperty("rating").GetInt32();
    }

    private static async Task CheckActivityResourceSampleAsync(string root)
    {
        var clock = new PairingClock();
        var directory = Directory.CreateDirectory(Path.Combine(root, "activity-sample")).FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor });
        const long gib = 1024L * 1024 * 1024;
        using var protection = new ResourceProtection(directory, settings, ram: () => (16UL * gib, 12UL * gib), clock: clock);
        await protection.InitializeAsync();
        protection.ApplyObservation(new(clock.Now, 16 * gib, 12 * gib, 0, 0,
            [new("gpu-a", "Same GPU", false, 16 * gib, 8 * gib), new("gpu-b", "Same GPU", false, 16 * gib, 2 * gib),
                new("integrated", "Shared memory", true, null, null)], "activity-fixture", [], true, null, TotalCpu: 37, TotalGpu: 62));
        var sample = protection.ActivitySample();
        Check(sample is { CpuPercent: 37, GpuPercent: 62, RamUsedBytes: 4 * gib } && sample.At == clock.Now &&
            sample.Vram.Select(gpu => gpu.Id).SequenceEqual(new[] { "gpu-a", "gpu-b" }) &&
            sample.Vram.Select(gpu => gpu.AvailableBytes).SequenceEqual(new long?[] { 7 * gib, 13 * gib }),
            "resource timelines take CPU, GPU and RAM from one observation and keep identically named devices separate");
        clock.Now += TimeSpan.FromSeconds(10);
        Check(protection.ActivitySample() is null, "an old hardware reading is not reported as a fresh Activity sample");
    }
}
