using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static partial class PeerChecks
{
    internal static async Task RunSharedAliasAsync(string root)
    {
        var status = await Tailnet.ReadAsync(CancellationToken.None);
        await TestSharedAliasAsync(root, status, status.LocalAddresses.First());
        await TestSharedAliasPrioritiesAsync(root, status, status.LocalAddresses.First());
        Console.WriteLine("Shared alias routing checks passed.");
    }

    private static async Task TestSharedAliasAsync(string root, TailnetStatus status, IPAddress address)
    {
        const string alias = "pooled-chat";
        const string smallId = "fixture-text";
        var legacyInstance = "mango-" + new string('7', 64);
        const string largeId = "fixture-vision";
        var runtimeId = Guid.NewGuid().ToString("N");
        const string imageId = "fixture-draw";
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(18) };
        var calls = new ConcurrentDictionary<string, TaskCompletionSource<string>>(StringComparer.Ordinal);
        var holds = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        await using var smallProvider = await StartAliasProviderAsync(smallId, 200_000, false, imageId, calls, holds, legacyInstance);
        await using var largeProvider = await StartAliasProviderAsync(largeId, 262_144, true, imageId, calls, holds, runtimeId);
        await using var small = await Host.StartAsync(Path.Combine(root, "alias-small"), status, Port(address));
        await using var large = await Host.StartAsync(Path.Combine(root, "alias-large"), status, Port(address));
        var created = await Local(http, small, "network/create", new { name = "Alias small", password = Password, benchmarkPolicy = BenchmarkPolicy.Never });
        await Local(http, large, "network/join", new JoinNetworkRequest("Alias large", small.TailAddress,
            created.GetProperty("identity").GetProperty("id").GetGuid(), Password, BenchmarkPolicy.Never));
        await Register(small, smallProvider, smallId);
        await Register(large, largeProvider, largeId);
        await Eventually(() => new[] { small, large }.All(host => host.Network.Snapshot.Records.Catalogs.Count(catalog =>
            catalog.Role == LocalRole.Contributor && catalog.Models.Any(model => model.EffectiveAlias == alias && model.LocallyAvailable == true)) == 2),
            "both hosts receive both applied alias entries");

        Task<JsonElement> Chat(string prompt, Host? ingress = null) => Request(http, HttpMethod.Post,
            (ingress ?? small).LocalAddress + "/v1/chat/completions", (ingress ?? small).Session,
            new { model = alias, messages = new[] { new { role = "user", content = prompt } }, max_tokens = 16 });
        Task<string> Started(string prompt) => calls.GetOrAdd(prompt, _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
            .Task.WaitAsync(TimeSpan.FromSeconds(7));
        void Hold(string prompt) => holds[prompt] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Release(string prompt) => holds[prompt].TrySetResult();
        static string Served(JsonElement response) => response.GetProperty("id").GetString()!;

        var catalogue = await Request(http, HttpMethod.Get, small.LocalAddress + "/v1/models", small.Session);
        var listed = catalogue.GetProperty("data").EnumerateArray().Single(item => item.GetProperty("id").GetString() == alias);
        Check(listed.GetProperty("context_size").GetInt32() == 262_144, "a shared alias advertises the largest observed context");
        Check(!catalogue.GetProperty("data").EnumerateArray().Any(item => new[] { legacyInstance, runtimeId }.Contains(item.GetProperty("id").GetString())),
            "the model list uses stable names for both legacy Mango and native UUID instances");
        var ordinary = await Request(http, HttpMethod.Post, large.LocalAddress + "/v1/chat/completions", large.Session, new
        {
            model = alias, messages = new[] { new { role = "user", content = "ordinary text" } },
            tools = new[] { new { type = "function", function = new { name = "lookup" } } }
        });
        Check(Served(ordinary) == smallId && ordinary.GetProperty("model").GetString() == alias,
            "a forwarded legacy instance returns only the requested public alias");
        Check(small.Network.SampleLocalSlotUsage() == 1 && large.Network.SampleLocalSlotUsage() == 0,
            "only the worker records slot usage for a forwarded request");
        await Request(http, HttpMethod.Post, large.LocalAddress + "/v1/chat/completions", large.Session, new
        {
            model = legacyInstance, messages = new[] { new { role = "user", content = "private identifier" } }
        }, expected: 400);
        var key = (await Issue(http, large, await Unlock(http, large, Password), "fixture-bot")).GetProperty("secret").GetString();
        var toolReply = await Request(http, HttpMethod.Post, large.TailAddress + "/v1/chat/completions", key, new
        {
            model = alias,
            messages = new[] { new { role = "system", content = "fixture tool request" },
                new { role = "user", content = "Previous turn" }, new { role = "user", content = "Choose a function" } },
            tools = new[] { "lookup", "check" }.Select(name => new { type = "function", function = new { name } }).ToArray(),
            tool_choice = "auto",
            max_tokens = 8192
        });
        Check(Served(toolReply) == smallId, "a scoped chat request with client tools can be forwarded to the capable alias host");
        var imageChat = new
        {
            model = alias,
            messages = new[] { new { role = "user", content = new[] { new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } } } } },
            max_tokens = 16
        };
        var picture = await Request(http, HttpMethod.Post, small.LocalAddress + "/v1/chat/completions", small.Session, imageChat);
        Check(Served(picture) == largeId, "image input goes only to the capable deployment");
        Check(large.Network.SampleLocalSlotUsage() == 0.5, "the active chat fills one of the two local model slots");
        var endpoint = small.TailAddress + "/v1/chat/completions";
        await BrowserRequest(http, endpoint, key, imageChat, expected: 403);
        var vision = await Local(http, small, "network/keys", new
        {
            name = "browser-vision", priority = "normal", scopes = new[] { "chat", "imageInput" }, neverExpires = true
        }, await Unlock(http, small, Password), method: HttpMethod.Post);
        Check(Served(await BrowserRequest(http, endpoint, vision.GetProperty("secret").GetString(), imageChat)) == largeId,
            "an extension can send image chat with both required scopes");
        var longInput = new string('x', 220_000);
        Check(Served(await Chat(longInput)) == largeId && await Started(longInput) == largeId,
            "the larger context handles long text without trying the smaller deployment");
        Check(Served(await Chat("provider measured overflow")) == largeId && await Started("provider measured overflow") == smallId,
            "an authoritative context refusal before output safely retries the other deployment");
        Check(Served(await Chat("compressible " + new string('c', 300_000))) == largeId,
            "an uncertain byte estimate above both limits still allows native tokenization");
        await Request(http, HttpMethod.Post, small.LocalAddress + "/v1/chat/completions", small.Session, new
        {
            model = alias, messages = new[] { new { role = "user", content = new string('x', 270_000) } }, max_tokens = 16
        }, expected: 422);

        var firstPrompt = "compressible " + new string('a', 220_000);
        var secondPrompt = "compressible " + new string('b', 220_000);
        Hold(firstPrompt);
        Hold(secondPrompt);
        using (var first = await OpenStream(firstPrompt, small))
        using (var firstBody = new StreamReader(await first.Content.ReadAsStreamAsync()))
        {
            Check((await firstBody.ReadLineAsync())?.Contains("generating") == true, "the first native stream has generated output");
            using var second = await OpenStream(secondPrompt, large);
            using var secondBody = new StreamReader(await second.Content.ReadAsStreamAsync());
            Check((await secondBody.ReadLineAsync())?.Contains("generating") == true &&
                await Started(firstPrompt) != await Started(secondPrompt), "staggered long streams generate on different native workers");
            Release(firstPrompt);
            Release(secondPrompt);
            Check((await firstBody.ReadToEndAsync()).Contains("[DONE]") && (await secondBody.ReadToEndAsync()).Contains("[DONE]"),
                "both overlapping streams finish");
        }

        async Task CheckSplit(Host secondIngress, string pair)
        {
            var leftPrompt = "compressible left " + pair + new string('a', 220_000);
            var rightPrompt = "compressible right " + pair + new string('b', 220_000);
            Hold(leftPrompt);
            Hold(rightPrompt);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<HttpResponseMessage> Race(string prompt, Host ingress)
            {
                await start.Task;
                return await OpenStream(prompt, ingress);
            }
            var left = Race(leftPrompt, small);
            var right = Race(rightPrompt, secondIngress);
            start.SetResult();
            using var leftResponse = await left;
            using var rightResponse = await right;
            using var leftBody = new StreamReader(await leftResponse.Content.ReadAsStreamAsync());
            using var rightBody = new StreamReader(await rightResponse.Content.ReadAsStreamAsync());
            try
            {
                var outputs = await Task.WhenAll(leftBody.ReadLineAsync(), rightBody.ReadLineAsync());
                Check(outputs.All(line => line?.Contains("generating") == true && line.Contains($"\"model\":\"{alias}\"")) &&
                    await Started(leftPrompt) != await Started(rightPrompt),
                    $"simultaneous requests through {pair} generate on different workers before either is released");
            }
            finally { Release(leftPrompt); Release(rightPrompt); }
            Check((await leftBody.ReadToEndAsync()).Contains("[DONE]") && (await rightBody.ReadToEndAsync()).Contains("[DONE]"),
                "both simultaneously submitted streams complete");
        }

        await CheckSplit(small, "one ingress");
        await CheckSplit(large, "two ingresses");

        Hold("draw blocker");
        Hold("queued first");
        var drawing = Request(http, HttpMethod.Post, large.LocalAddress + "/v1/images/generations", large.Session,
            new { model = imageId, prompt = "draw blocker", size = "64x64" });
        Check(await Started("draw blocker") == imageId, "a different ingress occupies the large host doing image work");
        var lowKey = (await Local(http, large, "network/keys", new
        {
            name = "low-priority responder", priority = "low", scopes = new[] { "chat", "imageInput" }, neverExpires = true
        }, await Unlock(http, large, Password), HttpMethod.Post)).GetProperty("secret").GetString();
        Check(Served(await Request(http, HttpMethod.Post, large.TailAddress + "/v1/chat/completions", lowKey, new
        {
            model = alias, messages = new[] { new { role = "user", content = "low-priority independent request" } }
        })) == smallId && !drawing.IsCompleted, "a low-priority client uses the free alias host during higher-priority work");

        var independentVision = await Request(http, HttpMethod.Post, large.TailAddress + "/v1/chat/completions", lowKey, new
        {
            model = alias,
            messages = new[] { new { role = "user", content = new[] { new { type = "image_url",
                image_url = new { url = "data:image/png;base64,AAAA" } } } } }
        });
        Check(Served(independentVision) == largeId && !drawing.IsCompleted,
            "vision uses an independent loaded deployment while image generation continues");

        var queuedFirst = Chat("queued first");
        Check(await Started("queued first") == smallId, "text uses the open host while the image endpoint is active");
        Check(Served(await Chat("queued second")) == largeId && !drawing.IsCompleted,
            "when both nodes are busy, the second text request uses a free slot on the image host");
        Release("queued first");
        Check(Served(await queuedFirst) == smallId && !drawing.IsCompleted, "the first text request completes without disturbing image generation");
        Check(Served(await Chat(longInput + " while drawing")) == largeId && !drawing.IsCompleted,
            "the context-fitting deployment can serve a long request while its image deployment is active");
        Release("draw blocker");
        await drawing;
        Check(calls.Values.All(call => call.Task.IsCompletedSuccessfully), "all provider calls settle");

        // Keep the stale catalog visible at ingress while the other enrolled listener is down.
        var restartNode = large.Network.Snapshot.Self!.Id;
        var previousEpoch = small.Network.Snapshot.Records.Catalogs.Single(catalog => catalog.Node == restartNode).SchedulingEpoch;
        var largePort = new Uri(large.TailAddress).Port;
        await large.DisposeAsync();
        var outageStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<JsonElement> OutageChat(string prompt)
        {
            Hold(prompt);
            await outageStart.Task;
            return await Chat(prompt);
        }
        var outageLeft = OutageChat("outage left");
        var outageRight = OutageChat("outage right");
        outageStart.SetResult();
        try
        {
            await Eventually(() => JsonSerializer.SerializeToElement(small.Network.SchedulingView(), Json)
                .GetProperty("waiting").GetInt32() == 1, "the surviving worker queues the second simultaneous request");
        }
        finally { Release("outage left"); Release("outage right"); }
        Check((await Task.WhenAll(outageLeft, outageRight)).All(response => Served(response) == smallId),
            "both outage requests finish on the surviving worker");
        await using var restored = await Host.StartAsync(Path.Combine(root, "alias-large"), status, largePort);
        // Peer readiness can precede publication of the restarted worker's serving catalog.
        await Eventually(() => small.Network.Snapshot.Records.Catalogs.Any(catalog =>
            catalog.Node == restartNode && catalog.Role == LocalRole.Contributor &&
            catalog.SchedulingEpoch is not null && catalog.SchedulingEpoch != previousEpoch &&
            catalog.Models.Any(model => model.EffectiveAlias == alias && model.Loaded && model.LocallyAvailable == true)),
            "the ingress sees the restarted worker's fresh eligible alias");
        await CheckSplit(small, "fresh requests after listener restart");

        Check(Served(await Chat("maintenance admission conflict")) == largeId &&
            await Started("maintenance admission conflict") == largeId,
            "a generic pre-inference conflict prefers the idle alternate with exactly one accepted execution");
        async Task<HttpResponseMessage> OpenStream(string prompt, Host ingress)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ingress.LocalAddress + "/v1/chat/completions");
            request.Headers.Authorization = new("Bearer", ingress.Session);
            request.Content = JsonContent.Create(new { model = alias, stream = true, messages = new[] { new { role = "user", content = prompt } } });
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            return response;
        }

        async Task Register(Host host, WebApplication provider, string native)
        {
            var admin = await Unlock(http, host, Password);
            var settings = (await Local(http, host, "settings")).GetProperty("settings").Deserialize<LocalSettings>(Json)!;
            await Local(http, host, "settings", new { settings = settings with { Role = LocalRole.Contributor } }, expected: 204);
            await Local(http, host, "providers", new { profile = "generic", mode = "attached", address = provider.Urls.Single() }, admin);
            var menu = await Local(http, host, "providers");
            var model = menu.GetProperty("models").EnumerateArray().Single(candidate =>
                candidate.GetProperty("model").GetProperty("nativeId").GetString() == native);
            await Local(http, host, "providers/models", new { id = model.GetProperty("id").GetString(), alias, revision = 0 }, admin, expected: 204);
        }
    }

    private static async Task TestSharedAliasPrioritiesAsync(string root, TailnetStatus status, IPAddress address)
    {
        const string alias = "benchmark-pool";
        const string slowId = "slow-chat";
        const string fastId = "fast-chat";
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(18) };
        var calls = new ConcurrentDictionary<string, TaskCompletionSource<string>>(StringComparer.Ordinal);
        var holds = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        await using var slowProvider = await StartAliasProviderAsync(slowId, 200_000, false, "drawing", calls, holds,
            benchmarkRate: 33.5, imageInput: true);
        var nativeBusy = false;
        var providerTime = new ProviderRecoveryChecks.MaintenanceClock();
        await using var fastProvider = await StartAliasProviderAsync(fastId, 262_144, false, "drawing", calls, holds,
            benchmarkRate: 379.5, providerBusy: () => Volatile.Read(ref nativeBusy), imageInput: true);
        await using var slow = await Host.StartAsync(Path.Combine(root, slowId), status, Port(address), benchmarkFixtures: true);
        await using var fast = await Host.StartAsync(Path.Combine(root, fastId), status, Port(address), benchmarkFixtures: true, providerTime: providerTime);
        var created = await Local(http, slow, "network/create", new { name = slowId, password = Password, benchmarkPolicy = BenchmarkPolicy.Never });
        await Local(http, fast, "network/join", new JoinNetworkRequest(fastId, slow.TailAddress,
            created.GetProperty("identity").GetProperty("id").GetGuid(), Password, BenchmarkPolicy.Never));
        await RegisterAndBenchmark(slow, slowProvider);
        await RegisterAndBenchmark(fast, fastProvider);
        await Eventually(() => slow.Network.Snapshot.Records.Catalogs.SelectMany(catalog => catalog.Models)
            .Count(model => model.EffectiveAlias == alias && model.Workloads?.Any(work => work.GenerationTokensPerSecond > 0) == true) == 2,
            "both benchmark rates reach the ingress through Mango's catalog");

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holds["hold fastest worker"] = done;
        var blocked = Chat([new { role = "user", content = "hold fastest worker" }]);
        var started = calls.GetOrAdd("hold fastest worker", _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        var history = Enumerable.Range(0, 40).Select(index => new { role = index % 2 == 0 ? "user" : "assistant", content = $"turn {index}" })
            .Append(new { role = "tool", content = "tool result for this exchange" }).ToArray();
        var data = "data:image/png;base64," + new string('A', 4 * 1024 * 1024);
        object Screenshot(string url) => new { role = "user", content = new[] { new { type = "image_url", image_url = new { url } } } };
        var opening = new { role = "user", content = "inspect this screen" };
        var repeat = new { role = "user", content = "repeatable independent input" };
        Task<string> contextOnly;
        try
        {
            Check(await started.Task.WaitAsync(TimeSpan.FromSeconds(7)) == fastId, "cold request prefers the highest measured generation rate");
            Check(await Chat([new { role = "user", content = "session on slower worker" }], "agent") == slowId,
                "an independent exchange uses the idle worker while the faster worker is busy");
            Check(await Chat([new { role = "user", content = "body session on slower worker" }], sessionId: "branch") == slowId,
                "an OpenRouter session can begin on the idle worker");
            Check(await Chat(history) == slowId, "a long agent exchange can start on the slower worker");
            Check(await Chat([opening, Screenshot(data)]) == slowId, "a large image exchange starts on the idle worker");
            Check(await Chat([repeat]) == slowId, "a repeated job can first run on the idle worker");
            contextOnly = Chat([new { role = "user", content = new string('x', 210_000) }]);
            await Eventually(() => JsonSerializer.SerializeToElement(fast.Network.SchedulingView(), Json).GetProperty("serving")
                .EnumerateArray().Any(entry => entry.GetProperty("reason").GetString() == "Reserved for the next safe start on this host."),
                "a provider-confirmed context refusal reserves the remaining worker without interrupting it");
        }
        finally { done.TrySetResult(); }
        Check(await blocked == fastId, "the independent request leaves the running fastest request alone");
        Check(await contextOnly == fastId, "the reserved request starts on the only context-fitting worker");
        Check(await Chat([new { role = "user", content = "next turn with explicit session" }], "agent") == slowId,
            "an explicit warm session stays on the slower loaded instance without a cache benchmark");
        var compacted = new { role = "user", content = "replacement history" };
        Check(await Chat([compacted], sessionId: "other") == fastId,
            "a different session under the same key can start on the faster remote worker");
        Check(await Chat([compacted], "other", sessionId: "branch", sessionHeader: "other") == slowId,
            "session_id takes precedence over both headers when the client replaces history");
        Check(await Chat([compacted], "other", sessionHeader: "branch") == slowId &&
            await Chat([compacted], "branch") == slowId,
            "the OpenRouter header precedes Mango-Session and all three forms share the same routing identity");
        Check(await Chat([..history, new { role = "user", content = "follow-up after the tool result" }]) == slowId,
            "matching long tool history stays on the same loaded instance");
        Check(await Chat([repeat]) == fastId, "replaying an identical prompt without a session is a fresh job");
        var next = new { role = "tool", content = "screenshot inspected" };
        Check(await Chat([new { content = opening.content, role = "user" }, Screenshot(data), next]) == slowId,
            "a tool follow-up retains a large image prefix despite JSON property order and an idle faster worker");
        Check(await Chat([opening, Screenshot(data[..^4] + "BBBB"), next]) == fastId,
            "changing the end of the image makes an independent request");
        Check(await Chat([new { role = "user", content = "context only fast can serve" }], "agent", 210_000) == fastId,
            "a known context constraint takes precedence over warmth");
        Check(await Chat([new { role = "user", content = "independent again" }]) == fastId,
            "unrelated calls with the same credential return to the fastest idle worker");

        // Both slots are occupied. Neither deployment reports a per-image token bound.
        // A larger context window must not attract the whole queue.
        Task<string> ImageJob(string name) => Chat([new { role = "user", content = name }, Screenshot("data:image/png;base64,AAAA")]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holds["first image"] = holds["second image"] = release;
        var first = ImageJob("first image");
        await Eventually(() => calls.ContainsKey("first image"), "the first image request starts");
        var second = ImageJob("second image");
        Task<string>[] queued;
        try
        {
            await Eventually(() => calls.ContainsKey("second image"), "the second image request starts independently");
            queued = [ImageJob("third image"), ImageJob("fourth image")];
            int Waiting(Host host) => JsonSerializer.SerializeToElement(host.Network.SchedulingView(), Json).GetProperty("waiting").GetInt32();
            await Eventually(() => Waiting(slow) + Waiting(fast) == 2, "both additional requests reach the queues");
            Check(Waiting(slow) == 1 && Waiting(fast) == 1, "independent image work is spread across occupied slots");
        }
        finally { release.TrySetResult(); }
        Check(await first != await second && await queued[0] != await queued[1], "each worker completes two requests");

        var seed = new { role = "user", content = "shared agent history" };
        var left = new { role = "tool", content = "left result" };
        var right = new { role = "tool", content = "right result" };
        Check(await Chat([seed]) == fastId, "a new agent starts on the fastest free worker");
        var branches = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holds[seed.content] = branches;
        var leftJob = Chat([seed, left]);
        Task<string> rightJob;
        int Running(Host host) => JsonSerializer.SerializeToElement(host.Network.SchedulingView(), Json).GetProperty("running").GetInt32();
        try
        {
            await Eventually(() => Running(fast) == 1, "the first continuation starts on its warm worker");
            rightJob = Chat([seed, right]);
            await Eventually(() => Running(slow) == 1 && Running(fast) == 1,
                "a second agent branching from the same prefix uses the open node");
        }
        finally { branches.TrySetResult(); }
        Check(await leftJob == fastId && await rightJob == slowId, "the concurrent branches finish on separate workers");
        Check(await Chat([seed, right, next]) == slowId && await Chat([seed, left, next]) == fastId,
            "both branches retain their respective workers as their histories grow");

        var fastNode = fast.Network.Snapshot.Self!.Id;
        bool ReportsBusy(bool busy) => slow.Network.Snapshot.Records.Catalogs.Any(catalog => catalog.Node == fastNode &&
            catalog.Models.Any(model => model.EffectiveAlias == alias && model.Busy == busy));
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await Eventually(() => ReportsBusy(false), "the fast worker has published its available slot");
            Volatile.Write(ref nativeBusy, true);
            await Local(http, fast, "providers/refresh", new { }, expected: 204);
            await Eventually(() => ReportsBusy(true), "the ingress records the provider's busy observation");
            Check(await Chat([new { role = "user", content = $"native busy {cycle}" }]) == slowId,
                "a fresh native busy result routes to the slower worker");
            Volatile.Write(ref nativeBusy, false);
            providerTime.Advance(ProviderLimits.RefreshCoalesceInterval);
            Check(await Chat([new { role = "user", content = $"native now free {cycle}" }]) == fastId,
                "the next route probe recovers the fastest worker from stale native occupancy");
            providerTime.Advance(ProviderLimits.RefreshCoalesceInterval);
        }

        async Task<string> Chat(object[] messages, string? session = null, int maxTokens = 16,
            string? sessionId = null, string? sessionHeader = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, slow.LocalAddress + "/v1/chat/completions")
            {
                Content = sessionId is null
                    ? JsonContent.Create(new { model = alias, messages, max_tokens = maxTokens })
                    : JsonContent.Create(new { model = alias, messages, max_tokens = maxTokens, session_id = sessionId })
            };
            request.Headers.Authorization = new("Bearer", slow.Session);
            if (session is not null)
                request.Headers.Add("Mango-Session", session);
            if (sessionHeader is not null)
                request.Headers.Add("X-Session-ID", sessionHeader);
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        async Task RegisterAndBenchmark(Host host, WebApplication provider)
        {
            var admin = await Unlock(http, host, Password);
            var settings = (await Local(http, host, "settings")).GetProperty("settings").Deserialize<LocalSettings>(Json)!;
            await Local(http, host, "settings", new { settings = settings with { Role = LocalRole.Contributor } }, expected: 204);
            await Local(http, host, "providers", new { profile = "generic", mode = "attached", address = provider.Urls.Single() }, admin);
            var id = (await Local(http, host, "providers")).GetProperty("models")[0].GetProperty("model").GetProperty("id").GetString();
            await Local(http, host, "providers/models", new { id, alias, revision = 0 }, admin, expected: 204);
            await Local(http, host, "resources/retry", new { deployment = id, operation = "chat", sampleOnly = true }, expected: 204);
        }
    }

    private static async Task<WebApplication> StartAliasProviderAsync(string native, int context, bool vision, string image,
        ConcurrentDictionary<string, TaskCompletionSource<string>> calls, ConcurrentDictionary<string, TaskCompletionSource> holds,
        string? instanceId = null, Func<string, object?>? usage = null, double? benchmarkRate = null, Func<bool>? providerBusy = null,
        bool imageInput = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        object Row(string id, string type, string[] modalities) => new
        {
            key = id, type, input_modalities = modalities, media_tokens_per_item = vision ? 512 : (int?)null,
            client_tools = !vision,
            loaded_instances = new[] { new { id = id == native ? instanceId ?? id : id, busy = providerBusy?.Invoke() ?? false,
                config = new { context_length = context, parallel = 1 } } }
        };
        app.MapGet("/api/v1/models", () => new { models = vision
            ? new[] { Row(native, "llm", ["text", "image"]), Row(image, "image", ["text"]) }
            : new[] { Row(native, "llm", imageInput ? ["text", "image"] : ["text"]) } });
        app.MapPost("/v1/chat/completions", async (HttpContext web) =>
        {
            using var body = await JsonDocument.ParseAsync(web.Request.Body, cancellationToken: web.RequestAborted);
            Check(body.RootElement.GetProperty("model").GetString() == (instanceId ?? native),
                "shared alias rewrites to the serving model's ID");
            Check(!body.RootElement.TryGetProperty("session_id", out _) && !web.Request.Headers.ContainsKey("X-Session-ID") &&
                !web.Request.Headers.ContainsKey("Mango-Session"), "routing identifiers stay out of local and remote provider requests");
            if (benchmarkRate is { } rate && body.RootElement.TryGetProperty("max_tokens", out var limit) && limit.GetInt32() == 128)
                return Results.Json(new { usage = new { prompt_tokens = 32, completion_tokens = 128 }, timings = new { predicted_per_second = rate } });
            var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
            var text = content.ValueKind == JsonValueKind.String ? content.GetString()! : "vision";
            if (!vision && text == "maintenance admission conflict")
            {
                web.Response.Headers["Mango-Inference-Admission"] = "rejected";
                return Results.Conflict();
            }
            Check(vision || content.ValueKind == JsonValueKind.String, "text-only fixture never receives an image");
            if (text == "fixture tool request")
                Check(!vision && body.RootElement.GetProperty("tools").GetArrayLength() == 2 &&
                    body.RootElement.GetProperty("max_tokens").GetInt32() == 8192,
                    "the serving host receives both function definitions and the caller's output limit");
            if (body.RootElement.TryGetProperty("stream", out var stream) && stream.GetBoolean())
            {
                web.Response.ContentType = "text/event-stream";
                var chunk = JsonSerializer.Serialize(new { model = instanceId ?? native, choices = new[] { new { delta = new { content = "generating" } } } });
                await web.Response.WriteAsync($"data: {chunk}\n\n", web.RequestAborted);
                await web.Response.Body.FlushAsync(web.RequestAborted);
                await Record(text, native, web.RequestAborted);
                await web.Response.WriteAsync("data: [DONE]\n\n", web.RequestAborted);
                return Results.Empty;
            }
            await Record(text, native, web.RequestAborted);
            var tokens = text.StartsWith("compressible ", StringComparison.Ordinal) ? text.Length / 4 : text.Length;
            if (tokens > context || !vision && text == "provider measured overflow")
                return Results.BadRequest(new { error = new { code = "context_length_exceeded" } });
            if (usage?.Invoke(text) is { } measured)
                return Results.Json(new { id = native, model = instanceId ?? native, usage = measured });
            return Results.Json(new { id = native, model = instanceId ?? native });
        });
        if (vision)
            app.MapPost("/v1/images/generations", async (HttpContext web) =>
            {
                using var body = await JsonDocument.ParseAsync(web.Request.Body, cancellationToken: web.RequestAborted);
                await Record(body.RootElement.GetProperty("prompt").GetString()!, image, web.RequestAborted);
                return Results.Json(new { data = new[] { new { b64_json = "AAAA" } } });
            });
        await app.StartAsync();
        return app;

        async Task Record(string name, string provider, CancellationToken cancellation)
        {
            calls.GetOrAdd(name, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(provider);
            if (holds.TryGetValue(name, out var hold))
                await hold.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellation);
        }
    }
}
