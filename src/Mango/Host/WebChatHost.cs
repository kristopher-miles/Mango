using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mango.Peers;
using Mango.Providers;

namespace Mango.Host;

internal sealed record WebChatSettings(string Mode, int Port, string? Address = null, string? Certificate = null,
    string? PrivateKey = null, string? Hostname = null, WebsiteSettings? Website = null)
{
    public static readonly WebChatSettings Off = new("off", 53783);
    public string? Origin() => Mode switch
    {
        "off" => null,
        "proxy" => $"https://{Website!.Names().First()}",
        "localhost" => $"http://127.0.0.1:{Port}",
        "https" => $"https://{Hostname ?? Address}:{Port}",
        _ => $"http://{Address}:{Port}"
    };
}

internal sealed record WebChatUpdate(WebChatSettings Settings, WebChatSettings Expected);
internal sealed record WebChatAddress(string Address, string Adapter, bool HasGateway);

internal sealed class WebChatHost(string directory, PeerNetwork peers) : IAsyncDisposable
{
    private readonly SnapshotFile<WebChatSettings> store = new(Path.Combine(directory, "webchat.json"), Validate);
    private readonly SemaphoreSlim writer = new(1);
    private WebApplication? listener;
    private string? error;

    // Only local and LAN pages can be framed by the dashboard.
    internal string? Origin => listener is null || store.Value.Mode == "proxy" ? null : store.Value.Origin();

    private static string? Validate(WebChatSettings value)
    {
        if (value.Mode is not ("off" or "localhost" or "http" or "https" or "proxy") || value.Port is < 1024 or > 65535)
            return "Choose a Webchat mode and a port between 1024 and 65535.";
        if (value.Mode == "proxy")
        {
            if (value.Website is null || value.Address != null || value.Hostname != null || value.Certificate != null || value.PrivateKey != null)
                return "A website requires proxy settings only. Mango binds to loopback.";
            return value.Website.Validate();
        }
        if (value.Website != null) return "Website settings require reverse proxy mode.";
        if (value.Mode is "http" or "https" && (!IPAddress.TryParse(value.Address, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != value.Address ||
            !IsLanAddress(address)))
            return "Choose a local-network IPv4 address.";
        if (value.Mode == "https" && value.Hostname is { } host &&
            (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns || host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))))
            return "Enter the DNS hostname on the certificate, or leave it blank for an IP certificate.";
        if (value.Mode == "https" && (!Path.IsPathFullyQualified(value.Certificate ?? "") || !Path.IsPathFullyQualified(value.PrivateKey ?? "")))
            return "Enter the absolute paths of the PEM certificate and private key.";
        return null;
    }

    private static bool IsLanAddress(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 ||
            b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254;
    }

    private static IEnumerable<WebChatAddress> Addresses()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            var properties = adapter.GetIPProperties();
            var gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !g.Address.Equals(IPAddress.Any));
            foreach (var entry in properties.UnicastAddresses)
                if (entry.Address.AddressFamily == AddressFamily.InterNetwork && IsLanAddress(entry.Address))
                    yield return new(entry.Address.ToString(), adapter.Name, gateway);
        }
    }

    public async Task InitializeAsync()
    {
        await store.LoadAsync(WebChatSettings.Off);
        try { listener = await StartAsync(store.Value, CancellationToken.None); }
        catch (Exception ex) when (ListenerFailure(ex)) { error = Problem(ex); }
    }

    private object View()
    {
        var interfaces = Addresses().OrderByDescending(a => a.HasGateway).ThenBy(a => a.Address, StringComparer.Ordinal)
            .DistinctBy(a => a.Address).ToArray();
        var settings = store.Value;
        return new { Settings = settings, Origin = listener is null ? null : settings.Origin(),
            Upstream = settings.Mode == "proxy" ? $"http://127.0.0.1:{settings.Port}" : null,
            Addresses = interfaces.Select(a => a.Address), Interfaces = interfaces,
            Error = error ?? store.RecoveryWarning };
    }

    public void Map(RouteGroupBuilder local)
    {
        local.MapGet("/webchat", View);
        local.MapPut("/webchat", (WebChatUpdate update, HttpContext context) => Update(update, context, false));
        local.MapPut("/webchat/website", (WebChatUpdate update, HttpContext context) => Update(update, context, true));
        local.MapPost("/webchat/check", (HttpContext context, CancellationToken _) => PeerRoutes.HandleAsync(context,
            token => listener is null ? throw new PeerFailure(409, "Webchat is not listening.") : Website.CheckAsync(store.Value, token)));
    }

    private Task Update(WebChatUpdate update, HttpContext context, bool websiteOnly) => PeerRoutes.HandleAsync(context,
        async token =>
        {
            if (update.Settings is null || update.Expected is null || Validate(update.Settings) is not null)
                throw new PeerFailure(400, update.Settings is null ? "Webchat settings are required." :
                    Validate(update.Settings) ?? "Reload the current Webchat settings.");
            await writer.WaitAsync(token);
            try
            {
                var previous = store.Value;
                if (previous != update.Expected)
                    throw new PeerFailure(409, "Webchat settings changed. Reload this page.");
                if (websiteOnly && (previous.Mode is not ("off" or "proxy") ||
                    update.Settings.Mode is not ("off" or "proxy") || update.Settings.Address != null ||
                    update.Settings.Hostname != null || update.Settings.PrivateKey != null || update.Settings.Certificate != null))
                    throw new PeerFailure(403, "Only the local owner can change LAN, certificate or localhost hosting.");
                await StopAsync();
                try
                {
                    listener = await StartAsync(update.Settings, token);
                    await store.UpdateAsync(_ => update.Settings, token);
                    error = null;
                }
                catch (Exception ex)
                {
                    await StopAsync();
                    try { listener = await StartAsync(previous, CancellationToken.None); }
                    catch (Exception restore) when (ListenerFailure(restore)) { error = Problem(restore); }
                    if (ListenerFailure(ex)) throw new PeerFailure(409, Problem(ex));
                    throw;
                }
                return View();
            }
            finally { writer.Release(); }
        });

    private static bool ListenerFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or ArgumentException or InvalidOperationException or SocketException;

    private static string Problem(Exception ex) => ex is CryptographicException or ArgumentException
        ? "Could not open the Webchat TLS certificate and matching private key."
        : "Could not start Webchat. Check the selected address, port and certificate paths.";

    private async Task<WebApplication?> StartAsync(WebChatSettings settings, CancellationToken cancellation)
    {
        if (settings.Mode == "off") return null;
        var origin = new Uri(settings.Origin()!);
        var assets = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var website = settings.Website is { } config ? new Website(config, assets) : null;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = ProviderLimits.MaxRequestBytes;
            options.Limits.MaxConcurrentConnections = 256;
            options.Listen(settings.Mode is "localhost" or "proxy" ? IPAddress.Loopback : IPAddress.Parse(settings.Address!), settings.Port, endpoint =>
            {
                if (settings.Mode == "https")
                {
                    using var pem = X509Certificate2.CreateFromPemFile(settings.Certificate!, settings.PrivateKey!);
                    // SChannel requires a persisted key container during the listener's lifetime.
                    var cert = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
                    endpoint.UseHttps(cert);
                    endpoint.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(cert.Dispose);
                }
            });
        });
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var req = context.Request;
            var remote = context.Connection.RemoteIpAddress;
            var inference = req.Path.StartsWithSegments("/v1");
            if (website != null)
            {
                if (!await website.AcceptAsync(context, inference)) return;
            }
            else if (remote is null || !IPAddress.IsLoopback(remote) && !IsLanAddress(remote) ||
                !string.Equals(req.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                !inference && req.Headers.Origin.Count > 0 &&
                req.Headers.Origin.ToString() != origin.GetLeftPart(UriPartial.Authority))
            {
                await PeerRoutes.RejectAsync(context, 403, "The source address, Host header or origin is not allowed on this Webchat listener.");
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; " +
                "img-src 'self' blob:; media-src blob:; connect-src 'self'; frame-ancestors " +
                (website is null ? "http://127.0.0.1:*" : "'none'") + "; base-uri 'none'; form-action 'none'";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (inference)
                await peers.InferenceAsync(context, next, localSession: false);
            else await next(context);
        });
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase) && InferenceAccess.Of(context) is { } access)
                context.Response.Headers["Mango-Scopes"] = string.Join(',', access.Scopes.Select(s => s.ToString().ToLowerInvariant()));
            await next(context);
        });
        if (website != null)
        {
            app.Use(website.AfterAuthorizationAsync);
            app.MapGet("/", () => Results.Content(website.Page, "text/html"));
        }
        else app.MapGet("/", () => Results.File(Path.Combine(assets, "webchat/index.html"), "text/html"));
        foreach (var (url, file, type) in new[]
        {
            ("/agent.mjs", "webchat/agent.mjs", "text/javascript"),
            ("/workspace.mjs", "webchat/workspace.mjs", "text/javascript"),
            ("/formats.mjs", "webchat/formats.mjs", "text/javascript"),
            ("/codec-worker.mjs", "webchat/codec-worker.mjs", "text/javascript"),
            ("/codecs/NOTICE.txt", "webchat/codecs/NOTICE.txt", "text/plain"),
            ("/studio.css", "webchat/studio.css", "text/css"),
            ("/conversation.js", "webchat/conversation.js", "text/javascript"),
            ("/controls.js", "webchat/controls.js", "text/javascript"),
            ("/studio.js", "webchat/studio.js", "text/javascript"), ("/theme.js", "theme.js", "text/javascript"),
            ("/mango.css", "mango.css", "text/css"), ("/mango.svg", "mango.svg", "image/svg+xml"),
            ("/glyphs.svg", "glyphs.svg", "image/svg+xml")
        })
            app.MapGet(url, () => Results.File(Path.Combine(assets, file), type));
        foreach (var module in new[] { "zip", "forms", "pdf", "pdf.worker" })
        {
            app.MapGet($"/codecs/{module}.mjs", (HttpContext context) =>
            {
                context.Response.Headers.ContentEncoding = "gzip";
                return Results.File(Path.Combine(assets, "webchat", "codecs", module + ".mjs.gz"), "text/javascript");
            });
        }
        ProviderRoutes.MapInference(app, peers);
        try { await app.StartAsync(cancellation); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private async Task StopAsync()
    {
        var old = Interlocked.Exchange(ref listener, null);
        if (old is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await old.StopAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { await old.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        writer.Dispose();
    }
}
