using System.Net;
using Mango.Peers;

namespace Mango.Host;

internal sealed record WebsiteSettings(string Hosts, int RequestsPerMinute = 60, int ConcurrentRequests = 4)
{
    public string[] Names() => Hosts.Split(',', StringSplitOptions.TrimEntries);

    public string? Validate()
    {
        if (Hosts is not { Length: > 0 and <= 8192 } || Names().Any(host =>
            host.Length is 0 or > 253 || !host.Contains('.') || host.EndsWith('.') ||
            Uri.CheckHostName(host) != UriHostNameType.Dns ||
            host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))))
            return "Enter comma-separated DNS names without schemes, paths, ports or wildcards.";
        if (RequestsPerMinute is < 1 or > 10000 || ConcurrentRequests is < 1 or > 256)
            return "Choose 1–10000 requests per minute and 1–256 concurrent requests per key.";
        return null;
    }
}

// Created only for reverse proxy hosting. All domains on this listener share one budget per key.
internal sealed class Website(WebsiteSettings settings, string assets)
{
    private readonly HashSet<string> hosts = new(settings.Names(), StringComparer.OrdinalIgnoreCase);
    private readonly WebsiteBudget budget = new(settings);
    public string Page { get; } = LockedPage(assets);

    private static string LockedPage(string assets)
    {
        var html = File.ReadAllText(Path.Combine(assets, "webchat/index.html"));
        var start = html.IndexOf("<html ", StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("Missing Webchat template.");
        return html.Insert(start + 6, "data-website data-locked ");
    }

    public async Task<bool> AcceptAsync(HttpContext context, bool inference)
    {
        var req = context.Request;
        if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) || !req.Host.HasValue || !hosts.Contains(req.Host.Value!) ||
            req.Headers["X-Forwarded-Proto"].ToString() != "https" ||
            !inference && req.Headers.Origin.Count > 0 && !string.Equals(req.Headers.Origin.ToString(), $"https://{req.Host.Value}", StringComparison.OrdinalIgnoreCase))
        {
            await PeerRoutes.RejectAsync(context, 403, "Use the configured HTTPS Webchat address.");
            return false;
        }
        if (inference)
        {
            if (!PeerNetwork.IsPublicInferenceRequest(req))
            {
                await PeerRoutes.RejectAsync(context, 404, "Unknown public inference endpoint.");
                return false;
            }
            InferenceSource.Set(context, InferenceSource.FromProxy(context, "127.0.0.1"));
        }
        return true;
    }

    public async Task AfterAuthorizationAsync(HttpContext context, RequestDelegate next)
    {
        var access = InferenceAccess.Of(context);
        if (access?.KeyId is not { } id)
        {
            await next(context); // Static Webchat assets.
            return;
        }
        if (HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.Headers["Mango-Scopes"] = string.Join(',', access.Scopes.Select(s => s.ToString().ToLowerInvariant()));
            await next(context);
            return;
        }
        if (!budget.TryEnter(id, Environment.TickCount64))
        {
            await PeerRoutes.RejectAsync(context, 429, "This key has reached the website request limit. Try again shortly.");
            return;
        }
        try { await next(context); }
        finally { budget.Leave(id); }
    }

    public static async Task<object> CheckAsync(WebChatSettings settings, CancellationToken cancellation)
    {
        if (settings.Website is null)
            throw new PeerFailure(409, "Enable website hosting before checking the upstream.");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}"), Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Host = settings.Website.Names().First();
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        try
        {
            using var page = await http.GetAsync("/", cancellation);
            using var models = await http.GetAsync("/v1/models", cancellation);
            return new { LockedPage = page.IsSuccessStatusCode && (await page.Content.ReadAsStringAsync(cancellation))
                .Contains("data-website data-locked", StringComparison.Ordinal), RequiresKey = models.StatusCode == HttpStatusCode.Unauthorized };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellation.IsCancellationRequested)
        { throw new PeerFailure(502, "The local website upstream did not respond."); }
    }
}

internal sealed class WebsiteBudget(WebsiteSettings settings)
{
    private readonly Dictionary<Guid, int> active = [];
    private readonly Dictionary<Guid, int> counts = [];
    private long start;

    public bool TryEnter(Guid key, long now)
    {
        lock (active)
        {
            if (counts.Count == 0 || now - start >= 60000)
            {
                start = now;
                counts.Clear();
            }
            var running = active.GetValueOrDefault(key);
            var used = counts.GetValueOrDefault(key);
            if (running >= settings.ConcurrentRequests || used >= settings.RequestsPerMinute) return false;
            active[key] = running + 1;
            counts[key] = used + 1;
            return true;
        }
    }

    public void Leave(Guid key)
    {
        lock (active)
            if (--active[key] == 0) active.Remove(key);
    }
}
