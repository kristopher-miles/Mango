using System.Net.Http.Json;
using System.Text.Json;
using Mango.Providers;

internal static partial class PeerChecks
{
    private const string ExtensionOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";
    private const string WebOrigin = "https://client.example";

    private static async Task CheckBrowserInferenceAsync(HttpClient http, Host host, string key, object chat)
    {
        var tail = host.TailAddress;
        var local = host.LocalAddress;
        foreach (var route in Enum.GetValues<InferenceOperation>().Select(InferencePaths.Path))
        {
            await BrowserRequest(http, tail + route, preflight: "POST");
            await BrowserRequest(http, tail + route, body: new { }, expected: 401);
        }
        foreach (var route in new[] { "/v1/models", "/v1/network/capacity", "/v1/network/capabilities" })
            await BrowserRequest(http, tail + route, preflight: "GET");
        foreach (var address in new[] { tail, local })
        {
            await BrowserRequest(http, address + "/v1/models", key);
            await BrowserRequest(http, address + "/v1/models", key, origin: null, cors: false);
            await BrowserRequest(http, address + "/v1/chat/completions", preflight: "POST", origin: WebOrigin);
            foreach (var origin in new[] { ExtensionOrigin, "moz-extension://a219b35a-f2b3-4434-ada9-7dba0314c5ba", WebOrigin })
            {
                var reply = await BrowserRequest(http, address + "/v1/chat/completions", key, chat, origin: origin);
                Check(reply.GetProperty("id").GetString() == "fixture-response", "keyed browser chat reaches the provider");
            }
            await BrowserRequest(http, address + "/v1/embeddings", key, new { }, expected: 403);
            await BrowserRequest(http, address + "/v1/models", "invalid", expected: 401);
            await BrowserRequest(http, address + "/v1/models", preflight: "POST", expected: 404, cors: false);
            await BrowserRequest(http, address + "/v1/unknown", key, expected: 404, cors: false);
            await BrowserRequest(http, address + "/v1/models", key, wrongHost: true, expected: 403, cors: false);
        }
        await BrowserRequest(http, local + "/v1/models", host.Session, expected: 401);
        await BrowserRequest(http, local + "/v1/models", host.Session, origin: null, expected: 401, cors: false);
        await BrowserRequest(http, local + "/api/local/settings", host.Session, expected: 403, cors: false);
        await BrowserRequest(http, local + "/api/local/settings", preflight: "PUT", expected: 403, cors: false);
        await BrowserRequest(http, tail + "/peer/admin/run", key, new { }, expected: 403, cors: false);
        await BrowserRequest(http, tail + "/peer/admin/login", preflight: "POST", expected: 403, cors: false);
        await BrowserRequest(http, tail + "/peer/info", key, origin: null, expected: 403, cors: false);
    }

    internal static async Task<JsonElement> BrowserRequest(HttpClient http, string url, string? key = null, object? body = null,
        string? preflight = null, string? origin = ExtensionOrigin, int expected = 200, bool cors = true, bool wrongHost = false)
    {
        var method = preflight is not null ? HttpMethod.Options : body is null ? HttpMethod.Get : HttpMethod.Post;
        using var request = new HttpRequestMessage(method, url);
        if (origin is not null) request.Headers.Add("Origin", origin);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        if (wrongHost) request.Headers.Host = $"foreign.example:{request.RequestUri!.Port}";
        if (key is not null) request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        const string headers = "authorization, content-type, x-session-id, mango-session, x-client-info";
        if (preflight is not null)
        {
            request.Headers.Add("Access-Control-Request-Method", preflight);
            request.Headers.Add("Access-Control-Request-Headers", headers);
            if (expected == 200) expected = 204;
        }
        using var response = await http.SendAsync(request);
        Check((int)response.StatusCode == expected, $"{method} {url} expected {expected}, received {response.StatusCode}");
        Check(!response.Headers.Contains("Access-Control-Allow-Credentials") &&
            (cors ? response.Headers.GetValues("Access-Control-Allow-Origin").Single() == "*" :
                !response.Headers.Contains("Access-Control-Allow-Origin")), $"browser access for {url}");
        if (expected == 204)
        {
            Check(response.Headers.GetValues("Access-Control-Allow-Methods").Single() == preflight &&
                response.Headers.GetValues("Access-Control-Allow-Headers").Single() == headers &&
                (await response.Content.ReadAsByteArrayAsync()).Length == 0, $"preflight for {url}");
            return default;
        }
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (expected >= 400)
            Check(response.Content.Headers.ContentType?.MediaType == "application/json" &&
                !string.IsNullOrWhiteSpace(result.GetProperty("error").GetProperty("message").GetString()),
                $"descriptive rejection for {url}");
        return result;
    }
}
