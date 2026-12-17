using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Mango.Host;
using Mango.Providers;
using Microsoft.AspNetCore.Http.Features;

namespace Mango.Peers;

internal static class PeerRoutes
{
    public static void MapLocal(RouteGroupBuilder local, PeerNetwork peers)
    {
        var network = local.MapGroup("/network");
        peers.MapLocalLogs(local);
        network.MapGet("", (HttpRequest request) => peers.View(request));
        network.MapGet("/scheduling", () => peers.SchedulingView());
        network.MapGet("/activity", (HttpContext context) => HandleAsync(context, peers.NetworkActivityAsync));
        network.MapGet("/events", (HttpContext context) => HandleAsync(context,
            token => peers.WatchDashboardAsync(context, token), noContent: false));
        network.MapPut("/queue", (QueueSettings input, HttpContext context) =>
            HandleAsync(context, token => peers.SetQueuePolicyAsync(context.Request, input.WaitSeconds, token, input.ExpectedWaitSeconds)));
        network.MapPut("/models", (SharedModelUpdate input, HttpContext context) =>
            HandleAsync(context, token => peers.SetModelIntentAsync(context.Request, input, token)));
        network.MapPut("/providers", (SharedProviderUpdate input, HttpContext context) =>
            HandleAsync(context, token => peers.SetProviderIntentAsync(context.Request, input, token)));
        network.MapPut("/discover", (DiscoveryRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.DiscoverAsync(input.Address, token)));
        network.MapPut("/refresh", (HttpContext context) => HandleAsync(context, peers.RefreshAsync));
        network.MapPut("/create", (CreateNetworkRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.CreateAsync(input, token)));
        network.MapPut("/join", (JoinNetworkRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.JoinAsync(input, token)));
        network.MapPost("/pairing-code", (HttpRequest request, HttpContext context) =>
            HandleAsync(context, token => peers.IssuePairingAsync(request, token)));
        network.MapPost("/login-code", (HttpRequest request, HttpContext context) =>
            HandleAsync(context, _ => Task.FromResult(peers.IssueBrowserLoginCode(request))));
        network.MapPut("/unlock", (UnlockRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.UnlockAsync(input, context.Connection.RemoteIpAddress!, token)));
        network.MapPut("/lock", (HttpRequest request) =>
        {
            peers.Lock(request);
            return Results.NoContent();
        });
        network.MapPut("/recover", (RecoverRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.RecoverAsync(input, token)));
        network.MapPut("/password", (ChangePasswordRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.ChangePasswordAsync(context.Request, input, token)));
        network.MapPut("/reset", (ResetRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.ResetAsync(context.Request, input, token)));
        network.MapPost("/keys", (KeyIssueRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.IssueAsync(context.Request, input, token)));
        network.MapDelete("/keys/{id:guid}", (Guid id, HttpContext context) =>
            HandleAsync(context, token => peers.RevokeAsync(context.Request, id, token)));
        network.MapDelete("/nodes/{id:guid}", (Guid id, HttpContext context) =>
            HandleAsync(context, token => peers.RemoveAsync(context.Request, id, token)));
    }

    public static async Task<WebApplication> StartAsync(PeerNetwork peers, IPAddress[] addresses, int port, CancellationToken cancellation)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxConcurrentConnections = 1536;
            options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            options.Limits.MaxRequestBodySize = PeerLimits.ControlBytes;
            foreach (var address in addresses)
                options.Listen(address, port);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (!addresses.Contains(context.Connection.LocalIpAddress) || !Tailnet.Contains(context.Connection.RemoteIpAddress) ||
                request.Host.Port != port || !IPAddress.TryParse(request.Host.Host.Trim('[', ']'), out var host) ||
                !host.Equals(context.Connection.LocalIpAddress))
            {
                await RejectAsync(context, 403, "The source address or Host header is not allowed on this Tailscale listener.");
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            if (request.Path.StartsWithSegments("/v1"))
            {
                await peers.InferenceAsync(context, next, localSession: false);
                return;
            }
            if (request.Headers.Origin.Count != 0 || request.Headers.ContainsKey("Sec-Fetch-Site"))
            {
                await RejectAsync(context, 403, "Browser requests on this listener are limited to inference.");
                return;
            }
            if (!request.Path.StartsWithSegments("/peer"))
            {
                await RejectAsync(context, 404, "Unknown Mango endpoint.");
                return;
            }
            context.Response.Headers[PeerNetwork.ReleaseHeader] = peers.Release.Wire;
            if (request.Path.StartsWithSegments("/peer/admin"))
            {
                if (MangoRelease.Parse(request.Headers[PeerNetwork.ReleaseHeader].ToString())?.Window != peers.Release.Window)
                {
                    await RejectAsync(context, 426, "A compatible Mango release is required.");
                    return;
                }
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } adminLimit)
                    adminLimit.MaxRequestBodySize = 16 * 1024;
                await next(context);
                return;
            }
            if (request.Path.Equals("/peer/info", StringComparison.OrdinalIgnoreCase) ||
                request.Path.Equals("/peer/enroll", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Path.Equals("/peer/enroll", StringComparison.OrdinalIgnoreCase) &&
                    MangoRelease.Parse(request.Headers[PeerNetwork.ReleaseHeader].ToString())?.Window != peers.Release.Window)
                {
                    await RejectAsync(context, 426, "A compatible Mango release is required.");
                    return;
                }
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = 4096;
                await next(context);
                return;
            }
            var access = peers.Authenticate(request);
            if (access is null)
            {
                await RejectAsync(context, 401, "Peer authentication is required.");
                return;
            }
            peers.SetResponseHeaders(context.Response);
            if (!peers.ObserveRelease(access.Node, request.Headers[PeerNetwork.ReleaseHeader].ToString()))
            {
                await RejectAsync(context, 426, "A compatible Mango release is required.");
                return;
            }
            if (access.Notice is { } notice)
            {
                context.Response.StatusCode = 409;
                await context.Response.WriteAsJsonAsync(notice, context.RequestAborted);
                return;
            }
            context.Items[typeof(PeerAuthentication)] = access;
            peers.ObservePeer(access.Node, request);
            await next(context);
        });

        var peer = app.MapGroup("/peer");
        peers.Administration?.Map(peer.MapGroup("/admin"));
        peer.MapGet("/info", () => peers.Introduction() is { } info ? Results.Json(info) : Results.NotFound());
        peer.MapPost("/enroll", (EnrollmentRequest input, HttpContext context) =>
            HandleAsync(context, token => peers.AcceptEnrollmentAsync(input, context.Connection.RemoteIpAddress!, token)));
        peer.MapPost("/login-code/claim", (LoginCodeClaim input, HttpContext context) =>
            peers.Administration!.Claim(peers.Snapshot, input, ((PeerAuthentication)context.Items[typeof(PeerAuthentication)]!).Node));
        peer.MapPost("/login-code/check", (LoginCodeCheck input, HttpContext context) =>
            peers.Administration!.Check(peers.Snapshot, input, ((PeerAuthentication)context.Items[typeof(PeerAuthentication)]!).Node));
        peer.MapGet("/ping", () => Results.NoContent());
        peer.MapGet("/statistics", (bool? detail, HttpContext context) => HandleAsync(context,
            token => peers.ReadNodeActivityAsync(detail == true, token)));
        peer.MapGet("/capabilities", (string? modality, HttpContext context) => HandleAsync(context,
            _ => Task.FromResult(peers.ReadNodeCapabilities(modality))));
        peer.MapGet("/versions", () => new PeerVersions(peers.Snapshot.Versions));
        peer.MapPost("/pull", (PeerVersions known) => PeerNetwork.ValidVersions(known.Records)
            ? Results.Json(peers.Snapshot.Records.Delta(known.Records)) : Results.BadRequest());
        peer.MapPost("/push", (NetworkRecords incoming, HttpContext context) =>
            HandleAsync(context, token => peers.MergeAsync(incoming, token)));
        peer.MapPost("/notice", (PeerNotice notice, HttpContext context) =>
            HandleAsync(context, token => peers.ApplyNoticeAsync(notice, token)));
        peer.MapPost("/update", (UpdateOffer offer, HttpContext context) =>
            HandleAsync(context, token => peers.Updates?.OfferAsync(offer, token) ??
                Task.FromResult(new UpdateReply("This installation cannot update automatically"))));
        peer.MapGet("/key/{id:guid}", (Guid id) => new PeerKeyReply(peers.Snapshot.Keys.GetValueOrDefault(id)));
        peers.MapAttemptRoutes(peer);
        peers.MapPeerLogs(peer);
        ProviderRoutes.MapInference(app, peers);
        try
        {
            await app.StartAsync(cancellation);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal static Task RejectAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        var type = status switch
        {
            401 or 403 => "authorization_error",
            >= 500 => "server_error",
            _ => "invalid_request_error"
        };
        return context.Response.WriteAsJsonAsync(new { error = new { message, type } }, context.RequestAborted);
    }

    internal static Task HandleAsync<T>(HttpContext context, Func<CancellationToken, Task<T>> action) =>
        HandleAsync(context, async token => await context.Response.WriteAsJsonAsync(await action(token), token), noContent: false);

    internal static async Task HandleAsync(HttpContext context, Func<CancellationToken, Task> action, bool noContent = true)
    {
        try
        {
            await action(context.RequestAborted);
            if (noContent)
                context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (PeerFailure error)
        {
            context.Response.StatusCode = error.Status;
            await context.Response.WriteAsJsonAsync(new { error = error.Message, code = error.Code }, context.RequestAborted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            context.Response.StatusCode = 500;
            await context.Response.WriteAsJsonAsync(new { error = "Mango could not save network state." }, context.RequestAborted);
        }
    }

    private sealed record DiscoveryRequest(string? Address);
    private sealed record QueueSettings(int WaitSeconds, int? ExpectedWaitSeconds = null);
}
