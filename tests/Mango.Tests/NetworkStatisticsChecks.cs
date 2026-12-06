using System.Net;
using System.Text.Json;
using Mango.Host;
using Mango.Logging;
using Mango.Peers;

internal static partial class PeerChecks
{
    public static async Task CheckNetworkStatisticsAsync(string root)
    {
        var clock = new PairingClock();
        var tailnet = await Tailnet.ReadAsync(CancellationToken.None);
        var address = tailnet.LocalAddresses.First();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
        const string native = "fixture-shared-exact-text";
        const string leftAlias = "writer-left";
        const string rightAlias = "writer-right";
        await using var provider = await StartAliasProviderAsync(native, 2048, false, "fixture-image", new(), new());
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
        Check((await Get("capacity?minimumRating=5", key)).GetProperty("firstClassNodes").GetInt32() == 0,
            "the requested first-class threshold is applied consistently across peers");

        foreach (var (credential, content) in new[] { (key, "s1"), (key, "s2"), (secondKey, "s3") })
            await Request(http, HttpMethod.Post, right.TailAddress + "/v1/chat/completions", credential,
                new { model = leftAlias, messages = new[] { new { role = "user", content } } });
        var busy = await Get("capacity", key);
        var active = Node(busy, leftId);
        Check(busy.GetProperty("openFirstClassNodes").GetInt32() == 1 && active.GetProperty("clientsLast10Minutes").GetInt32() == 2 &&
            active.GetProperty("recentModels").EnumerateArray().Select(item => item.GetString()).SequenceEqual(new[] { leftAlias, leftAlias, leftAlias }) &&
            !active.TryGetProperty("firstClassRating", out _) && !active.TryGetProperty("requests", out _),
            "capacity counts distinct clients and returns the last three served aliases without scores or request details");
        var activity = await Local(http, right, "network/activity");
        Check(Node(activity, leftId).GetProperty("requests").EnumerateArray().Any(request => request.GetProperty("origin").GetGuid() == rightId),
            "the private Activity response carries ingress-to-serving flow");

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

        await left.DisposeAsync();
        var partial = await Get("capacity", key);
        Check(partial.GetProperty("nodes").GetArrayLength() == 1 && partial.GetProperty("missing")[0].GetProperty("id").GetGuid() == leftId,
            "an unavailable peer is listed as missing rather than idle");
        await using var restarted = await Host.StartAsync(leftDirectory, tailnet, leftPort, time: clock);
        var recovered = await Get("capacity", key);
        Check(Node(recovered, leftId).GetProperty("recentModels").GetArrayLength() == 3,
            "the restarted peer recovers its most recent served models from retained logs");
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
}
