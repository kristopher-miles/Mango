using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mango.Host;
using Mango.Logging;
using Mango.Peers;
using Mango.Providers;

internal static partial class PeerChecks
{
    public static async Task WebsiteChecksAsync(string root)
    {
        var settings = new WebsiteSettings("chat.example.com, family.example.com", 1, 1);
        var budget = new WebsiteBudget(settings with { RequestsPerMinute = 2 });
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        Check(budget.TryEnter(one, 0) && !budget.TryEnter(one, 1) && budget.TryEnter(two, 2),
            "concurrent request limits apply independently per key");
        budget.Leave(one);
        Check(budget.TryEnter(one, 5) && !budget.TryEnter(one, 60000), "a running request spans budget windows");
        budget.Leave(one);
        Check(budget.TryEnter(one, 60001), "finishing releases the slot");
        var status = await Tailnet.ReadAsync(default);
        var address = status.LocalAddresses.First();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };
        await using var provider = await StartLogProviderAsync();
        var path = Path.Combine(root, "web-host");
        var port = Port(IPAddress.Loopback);
        var proxy = new WebChatSettings("proxy", port, Website: settings);
        var update = new WebChatUpdate(proxy, WebChatSettings.Off);
        await using (var host = await Host.StartAsync(path, status, Port(address), withWebChat:true))
        {
            await Local(http, host, "network/create", new { name = "Web fixture", password = Password, role = "contributor", benchmarkPolicy = "never" });
            var admin = await Unlock(http, host, Password);
            await Local(http, host, "logs/settings", LogSettings(RequestLogMode.Sparse), admin);
            await Local(http, host, "providers", new { profile = "unslothStudio", mode = "attached",
                address = provider.Urls.Single(), token = "fixture-secret-for-provider" }, admin);
            var issued = await Issue(http, host, admin, "Website test");
            var key = issued.GetProperty("secret").GetString()!;
            var keyId = issued.GetProperty("key").GetProperty("id").GetGuid();
            await Local(http, host, "webchat/website", update with { Settings = new("http", port, "192.168.8.1") }, expected:403);
            await Local(http, host, "webchat/website", update with { Settings = proxy with { Website = new("*.example.com") } }, expected:400);
            var remote = host.TailAddress + "/peer/admin/";
            var owner = (await Request(http, HttpMethod.Post, remote + "login", body: new AdminLogin(Password, null)))
                .GetProperty("token").GetString()!;
            var enable = new AdminInvocation("webchat website", null, JsonSerializer.SerializeToElement(update, Json));
            await Request(http, HttpMethod.Post, remote + "run", body: enable, expected:401);
            await Request(http, HttpMethod.Post, remote + "run", body: enable, nodeAdmin:owner);
            await Local(http, host, "webchat/website", update, expected:409);
            var upstream = $"http://127.0.0.1:{port}";
            async Task<string> Send(string route, int code, string? credential = null, string? body = null,
                string domain = "chat.example.com", string scheme = "https", string? origin = null)
            {
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, upstream + route);
                request.Headers.Host = domain;
                request.Headers.Add("X-Forwarded-Proto", scheme);
                request.Headers.Add("X-Forwarded-For", "192.0.2.41");
                if (origin != null) request.Headers.Add("Origin", origin);
                if (credential != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                Check((int)response.StatusCode == code, $"{route} expected {code}, got {(int)response.StatusCode}");
                if (route == "/v1/models" && code == 200)
                    Check(response.Headers.GetValues("Mango-Scopes").Single() == "chat", "website reports key scopes");
                return text;
            }
            await Send("/", 403, scheme:"http");
            await Send("/", 403, domain:"foreign.example.com");
            await Send("/", 403, origin:"https://foreign.example.com");
            await Send("/v1/models", 200, key, origin:"https://foreign.example.com");
            Check((await Send("/", 200, domain:"family.example.com")).Contains("data-website data-locked"), "locked website page");
            foreach (var script in new[] { "conversation.js", "controls.js", "agent.mjs", "workspace.mjs", "formats.mjs", "codec-worker.mjs" })
                Check((await Send("/" + script, 200)).Length > 100, $"Webchat serves {script}");
            foreach (var codec in new[] { "zip", "forms", "pdf", "pdf.worker" })
            {
                using var asset = new HttpRequestMessage(HttpMethod.Get, upstream + $"/codecs/{codec}.mjs");
                asset.Headers.Host = "chat.example.com";
                asset.Headers.Add("X-Forwarded-Proto", "https");
                using var module = await http.SendAsync(asset);
                Check(module.IsSuccessStatusCode && module.Content.Headers.ContentEncoding.Contains("gzip") &&
                    module.Content.Headers.ContentType?.MediaType == "text/javascript", "compressed " + codec);
                using var gzip = new System.IO.Compression.GZipStream(await module.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
                await gzip.CopyToAsync(Stream.Null);
            }
            await Send("/codecs/missing.mjs", 404);
            foreach (var route in new[] { "/api/local/settings", "/peer/info", "/webchat", "/v1/network/capacity", "/v1/network/capabilities" })
                await Send(route, 404, key);
            await Send("/v1/models", 401);
            await Send("/v1/models", 401, host.Session);
            foreach (var operation in Enum.GetValues<InferenceOperation>())
            {
                var route = InferencePaths.Path(operation);
                await Send(route, 401, body:"{}");
                if (operation != InferenceOperation.Chat) await Send(route, 403, key, "{}");
            }
            using (var preflight = new HttpRequestMessage(HttpMethod.Options, upstream + "/v1/chat/completions"))
            {
                preflight.Headers.Host = "chat.example.com";
                preflight.Headers.Add("X-Forwarded-Proto", "https");
                preflight.Headers.Add("Origin", "https://foreign.example.com");
                preflight.Headers.Add("Access-Control-Request-Method", "POST");
                using var reply = await http.SendAsync(preflight);
                Check(reply.StatusCode == HttpStatusCode.NoContent, "preflight permits no inference");
            }
            await Send("/v1/chat/completions", 401, body:TextBody);
            await Send("/v1/audio/speech", 403, key, SpeechBody);
            await Eventually(() => host.Network.Snapshot.Records.Catalogs.Any(c => c.Models.Any(m =>
                m.ProviderIdentifiers!.Contains("fixture-chat"))), "website chat model ready");
            Check((await Send("/v1/models", 200, key)).Contains("fixture-chat"), "authorized model list");
            Check((await Send("/v1/chat/completions", 200, key, TextBody, origin:"https://chat.example.com")).Contains("[DONE]"),
                "stream through hosted listener");
            await Send("/v1/chat/completions", 429, key, TextBody, domain:"family.example.com");
            var records = await WaitForLogEntries(host.Network.Logs, host.Network.Snapshot.Self!.Id,
                entries => entries.Any(e => e.Kind == LogKind.Request));
            Check(records.Single(e => e.Kind == LogKind.Request).Source?.Address == "192.0.2.41", "proxy address captured");
            var day = LogDate();
            var report = await Local(http, host, $"logs/usage?from={day.AddDays(-1):yyyy-MM-dd}&through={day:yyyy-MM-dd}");
            var row = report.GetProperty("byKey").EnumerateArray().Single();
            Check(row.GetProperty("key").GetGuid() == keyId && row.GetProperty("requests").GetInt32() == 1 &&
                row.GetProperty("promptTokens").GetInt32() == 12 && row.GetProperty("outputTokens").GetInt32() == 3,
                "usage counts each request once, excluding attempts");
            await Local(http, host, $"logs/usage?from={day:yyyy-MM-dd}&through={day.AddDays(-1):yyyy-MM-dd}", expected:400);
            await Local(http, host, $"network/keys/{keyId}", admin:admin, method:HttpMethod.Delete, expected:200);
            await Send("/v1/models", 401, key);
        }
        await using var restarted = await Host.StartAsync(path, status, Port(address), withWebChat:true);
        var check = await Local(http, restarted, "webchat/check", method:HttpMethod.Post);
        Check(check.GetProperty("lockedPage").GetBoolean() && check.GetProperty("requiresKey").GetBoolean(), "proxy restart");
        await Local(http, restarted, "webchat/website", new WebChatUpdate(WebChatSettings.Off, proxy));
        Console.WriteLine("Website access, streaming, scope, rate, usage, revocation and restart checks passed.");
    }
}
