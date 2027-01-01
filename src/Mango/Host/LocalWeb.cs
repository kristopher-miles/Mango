using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mango.Peers;
using Mango.Providers;
using Mango.Resources;
using Microsoft.AspNetCore.Http.Features;

namespace Mango.Host;

internal sealed class LocalWeb
{
    internal const int DefaultPort = 53781;
    private const string LoopbackHost = "127.0.0.1";
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public string BrowserUrl(string origin) => $"{origin}/#session={token}";

    public WebApplication Build(int port, string dataDirectory, SnapshotFile<LocalSettings> settings, LoginStartup startup,
        ProviderCatalog providers, PeerNetwork peers, PublicIngress? ingress = null, int? unavailablePort = null, WebChatHost? webChat = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        var app = builder.Build();
        var tabs = new BrowserSessions(dataDirectory, TimeProvider.System);
        if (peers.Administration is { } administration)
            app.Lifetime.ApplicationStarted.Register(() => administration.SetLoopback(new Uri(app.Urls.Single()), token));
        app.Use(async (context, next) =>
        {
            var inference = context.Request.Path.StartsWithSegments("/v1");
            var localOrigin = IsLocalOrigin(context);
            if (!IsLoopbackHost(context) || !inference && !localOrigin)
            {
                await PeerRoutes.RejectAsync(context, 403, "The address, Host header or browser origin is not allowed on this local endpoint.");
                return;
            }

            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy =
                "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Content-Type-Options"] = "nosniff";
            headers.CacheControl = "no-store";
            if (webChat?.Origin is { } chatOrigin)
                headers.ContentSecurityPolicy += $"; frame-src {chatOrigin}";
            if (context.Request.Path.StartsWithSegments("/webchat"))
            {
                await PeerRoutes.RejectAsync(context, 404, "Webchat requires its own listener.");
                return;
            }
            var localApi = context.Request.Path.StartsWithSegments("/api/local");
            if (localApi)
            {
                if (!await HasSessionAsync(context, tabs))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Your local session has ended. Open Mango from the tray again.", code = "local_session_required" });
                    return;
                }
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                    bodyLimit.MaxRequestBodySize = 16 * 1024;
            }
            if (inference)
            {
                if (unavailablePort is not null)
                {
                    await PeerRoutes.RejectAsync(context, 503, "The local inference port is unavailable. Open Mango's Node port settings.");
                    return;
                }
                await peers.InferenceAsync(context, next, localOrigin && await HasSessionAsync(context, tabs));
                return;
            }
            await next(context);
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();

        var physicalRam = OperatingSystem.IsWindows() ? WindowsMemory.PhysicalBytes()
            : OperatingSystem.IsMacOS() ? MacObservation.ReadRam().Total
            : OperatingSystem.IsLinux() ? LinuxObservation.ReadRam().Total : (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var defaultRamMiB = LocalSettings.DefaultRamReserveMiB(physicalRam);
        var local = app.MapGroup("/api/local");
        local.MapPost("/browser-session", async () => new { Token = await tabs.IssueAsync() });
        local.MapGet("/settings", (HttpContext context) =>
        {
            var current = settings.Value;
            return new
            {
                dataDirectory,
                settings = current,
                nodePort = new
                {
                    value = current.NodePort ?? (unavailablePort ?? (port == 0 ? peers.ServicePort : port)),
                    loopbackPort = context.Connection.LocalPort,
                    unavailableLoopbackPort = unavailablePort,
                    tailnetPort = peers.ServicePort,
                    tailnetPortUnavailable = peers.ServicePortUnavailable,
                    firewallRepairAvailable = WindowsPeerFirewall.Available
                },
                defaultRamReserveMiB = defaultRamMiB,
                defaultVramReserveMiB = LocalSettings.DefaultVramReserveMiB,
                effectiveRamReserveMiB = current.EffectiveRamReserveMiB(defaultRamMiB),
                effectiveVramReserveMiB = current.EffectiveVramReserveMiB,
                recoveryWarning = settings.RecoveryWarning,
                strataHostAvailable = OperatingSystem.IsWindows(),
                startupAvailable = startup.Available,
                startsAtLogin = startup.IsEnabled()
            };
        });
        local.MapPut("/settings", async (SettingsUpdate update, CancellationToken cancellationToken) =>
        {
            try
            {
                if (update.Settings is null)
                    return Results.BadRequest(new { error = "Local settings are required." });
                await settings.UpdateAsync(current =>
                {
                    var next = update.Settings;
                    var reduced = next.HasReducedReserve(defaultRamMiB);
                    if (reduced && !current.ReducedReserveConsent && !update.AcceptReducedReserve)
                        throw new ArgumentException("Confirm the reduced memory reserve warning before saving.");
                    return next with
                    {
                        ReducedReserveConsent = current.ReducedReserveConsent || (reduced && update.AcceptReducedReserve),
                        MaintenanceDeferred = current.MaintenanceDeferred,
                        DailyUpdates = current.DailyUpdates,
                        PinVersion = current.PinVersion,
                        NodePort = current.NodePort
                    };
                }, cancellationToken);
                return Results.NoContent();
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = error.Message });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Results.Problem(title: "Mango could not save local settings.", detail: error.Message);
            }
        });
        local.MapPut("/node-port", (NodePortUpdate update, HttpContext context) => PeerRoutes.HandleAsync(context, async token =>
        {
            if (update.Port is < 1 or > 65535)
                throw new PeerFailure(400, "Enter a port between 1 and 65535.");
            if (ingress?.ConfiguredPort == update.Port)
                throw new PeerFailure(409, "Choose a different port from the public HTTPS upstream.");
            await settings.UpdateAsync(current => current with { NodePort = update.Port }, token);
        }));
        local.MapPost("/firewall/repair", (HttpContext context, CancellationToken _) => PeerRoutes.HandleAsync(context,
            _ => WindowsPeerFirewall.RequestAsync(peers.ServicePort)));
        local.MapPut("/startup", (StartupUpdate update) =>
        {
            try
            {
                startup.SetEnabled(update.Enabled);
                return Results.NoContent();
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = error.Message });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return Results.Problem(title: "Mango could not change Windows startup.", detail: error.Message);
            }
        });
        local.MapPatch("/settings", (LocalSettingsPatch patch, HttpContext context) => PeerRoutes.HandleAsync(context, async cancellation =>
        {
            var result = await settings.UpdateAsync(current => patch.Apply(current, defaultRamMiB), cancellation);
            if (patch.Changes!.Keys.Any(name => name is "dailyUpdates" or "maintenanceDeferred" or "pinVersion"))
                peers.Updates?.PreferencesChanged();
            return result;
        }));
        local.MapGet("/release", () => new
        {
            peers.Release, Updates = peers.Updates?.Status ?? "Automatic updates are unavailable.",
            settings.Value.MaintenanceDeferred, settings.Value.DailyUpdates, settings.Value.PinVersion, peers.Draining,
            CanUpdate = peers.Updates?.Available == true
        });
        local.MapPut("/release/deferral", (MaintenanceUpdate update, HttpContext context) => PeerRoutes.HandleAsync(context, async token =>
        {
            if (update.Deferred is null && update.Daily is null && update.PinVersion is null)
                throw new PeerFailure(400, "Specify at least one update preference.");
            if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && update.Daily == true && peers.Updates?.Available != true)
                throw new PeerFailure(409, "Automatic updates require Mango's managed launcher.");
            await settings.UpdateAsync(current => current with
            {
                MaintenanceDeferred = update.Deferred ?? current.MaintenanceDeferred,
                DailyUpdates = update.Daily ?? current.DailyUpdates,
                PinVersion = update.PinVersion ?? current.PinVersion
            }, token);
            peers.Updates?.PreferencesChanged();
        }));
        local.MapPost("/release/check", () =>
        {
            peers.Updates?.CheckNow();
            return Results.NoContent();
        });
        local.MapPost("/release/share", (HttpContext context, CancellationToken _) => PeerRoutes.HandleAsync(context, token =>
            peers.Updates?.ShareAsync(token) ??
            throw new PeerFailure(409, "Update sharing is unavailable.")));
        PeerRoutes.MapLocal(local, peers);
        peers.Administration?.Map(local.MapGroup("/admin"));
        ingress?.Map(local);
        webChat?.Map(local);
        ProviderRoutes.Map(app, local, providers, peers);
        return app;
    }

    private static bool IsLoopbackHost(HttpContext context) =>
        IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) &&
        IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) &&
        context.Request.Host.Host == LoopbackHost && context.Request.Host.Port == context.Connection.LocalPort;

    private static bool IsLocalOrigin(HttpContext context)
    {
        var request = context.Request;
        var localPort = context.Connection.LocalPort;
        var origin = request.Headers.Origin;
        if (origin.Count != 0 && (origin.Count != 1 || origin[0] != $"http://{LoopbackHost}:{localPort}"))
            return false;

        var fetchSite = request.Headers["Sec-Fetch-Site"];
        return fetchSite.Count == 0 || (fetchSite.Count == 1 && fetchSite[0] is "same-origin" or "none");
    }

    private async Task<bool> HasSessionAsync(HttpContext context, BrowserSessions tabs)
    {
        const string prefix = "Bearer ";
        var header = context.Request.Headers.Authorization;
        if (header.Count != 1 || header[0] is not { } value || value.Length != prefix.Length + token.Length ||
            !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var secret = value[prefix.Length..];
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(token)) ||
            await tabs.AcceptsAsync(secret);
    }

    private sealed record SettingsUpdate(LocalSettings? Settings, bool AcceptReducedReserve);
    private sealed record StartupUpdate([property: JsonRequired] bool Enabled);
    private sealed record NodePortUpdate([property: JsonRequired] int Port);
    private sealed record MaintenanceUpdate(bool? Deferred, bool? Daily, bool? PinVersion);
}
