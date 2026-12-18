using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mango.Host;
using Mango.Providers;
using Mango.Scheduling;

namespace Mango.Peers;

internal sealed record PlacementCheck(Guid? Key, string Deployment, InferenceShape Shape, bool Routing = false);
internal sealed record PlacementCheckReply(bool Eligible, bool? Busy = null, bool? Displaces = null, bool? NodeBusy = null,
    bool? ContextTooSmall = null, bool? Loaded = null, string? PlacementEpoch = null, string? Reason = null);
internal sealed record AttemptControl(Guid Attempt, int? FenceMilliseconds, string ServingEpoch);
internal sealed record RouteAdvice(Guid Request, Guid Suggested);

internal sealed partial class PeerNetwork
{
    private const string AttemptHeader = "Mango-Attempt";
    private const string EpochHeader = "Mango-Placement";
    private const string AttemptErrorHeader = "Mango-Attempt-Result";
    private const int MaxQueueMilliseconds = QueuePolicy.MaxWaitSeconds * 1000;
    private const int WarmWaitMilliseconds = 5000;

    private sealed class TrackedSubmission : HttpContent
    {
        private readonly HttpContent body;
        private int writing;

        public TrackedSubmission(HttpContent body)
        {
            this.body = body;
            foreach (var header in body.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        public bool WritingStarted => Volatile.Read(ref writing) != 0;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref writing, 1) != 0)
                throw new IOException("The forwarded inference body has already been submitted.");
            return body.CopyToAsync(stream, context, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = body.Headers.ContentLength ?? -1;
            return length >= 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                body.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed record ForwardTicket(Guid Request, Guid Attempt, Guid? Key, string Deployment,
        int AgeMilliseconds, int RemainingMilliseconds, string? Session, string ServingEpoch, InferenceSource? Source = null,
        Revision? LogGeneration = null, bool TryOtherHost = false, int PreferMilliseconds = 0,
        ContextRejection[]? ContextRejections = null)
    {
        public bool Valid => Request != Guid.Empty && Attempt != Guid.Empty && Key != Guid.Empty &&
            Deployment is { Length: > 0 and <= 128 } && AgeMilliseconds >= 0 && RemainingMilliseconds > 0 &&
            (long)AgeMilliseconds + RemainingMilliseconds <= MaxQueueMilliseconds &&
            PreferMilliseconds >= 0 && PreferMilliseconds <= Math.Min(RemainingMilliseconds, WarmWaitMilliseconds) &&
            (ContextRejections is null || ContextRejections.Length < MaxDestinations && ContextRejections.All(item => item is { Valid: true })) &&
            (Session is null || PeerCredentials.IsSecret(Session)) && Guid.TryParseExact(ServingEpoch, "N", out _) &&
            (Source is null or { Valid: true }) && (LogGeneration is null || PeerValidation.Valid(LogGeneration.Value));
    }

    public void MapAttemptRoutes(RouteGroupBuilder routes)
    {
        foreach (var operation in Enum.GetValues<InferenceOperation>())
            routes.MapPost($"/inference/{operation}", (HttpContext context) => ReceiveAttemptAsync(operation, context));
        routes.MapPost("/inference/eligible", (PlacementCheck input, CancellationToken cancellation) => CheckPlacementAsync(input, cancellation));
        routes.MapPost("/inference/control", async (AttemptControl input, HttpContext context) =>
        {
            if (input.Attempt == Guid.Empty || input.FenceMilliseconds is < 0 or > MaxQueueMilliseconds)
                return Results.BadRequest();
            if (input.ServingEpoch != schedulingEpoch)
                return Results.Json(new AttemptReply(AttemptState.Uncertain, 502, "The serving Mango process changed."), Json);
            var fence = input.FenceMilliseconds is { } duration ? clock.GetUtcNow().AddMilliseconds(duration) : (DateTimeOffset?)null;
            var result = await serving.StatusAsync(AuthenticatedNode(context), input.Attempt, fence, context.RequestAborted);
            return Results.Json(result, Json);
        });
        routes.MapPost("/inference/advice", (RouteAdvice input, HttpContext context) =>
        {
            ReceiveAdvice(AuthenticatedNode(context), input);
            return Results.NoContent();
        });
        routes.MapPost("/inference/yield", async (AttemptControl input, HttpContext context) =>
        {
            if (input.Attempt == Guid.Empty || input.FenceMilliseconds is not (>= 0 and <= MaxQueueMilliseconds))
                return Results.BadRequest();
            if (input.ServingEpoch != schedulingEpoch)
                return Results.Json(new AttemptReply(AttemptState.Uncertain), Json);
            return Results.Json(await serving.StatusAsync(AuthenticatedNode(context), input.Attempt,
                clock.GetUtcNow().AddMilliseconds(input.FenceMilliseconds.Value), context.RequestAborted, waitingOnly: true), Json);
        });
    }

    private static Guid AuthenticatedNode(HttpContext context) => ((PeerAuthentication)context.Items[typeof(PeerAuthentication)]!).Node;

    private async Task<PlacementCheckReply> CheckPlacementAsync(PlacementCheck check, CancellationToken cancellation)
    {
        if (!Ready)
            return new(false, Reason: "The serving node is reconciling network authority.");
        if (check.Shape is not { Valid: true } || check.Key == Guid.Empty || check.Deployment is not { Length: > 0 and <= 128 })
            return new(false, Reason: "The placement probe did not contain a valid deployment and request shape.");
        using var lease = AcquireLease(check.Key ?? Guid.Empty, null, check.Shape.Operation, out _, forwarded: true);
        return lease is null || !AllowsMedia(lease.Access, check.Shape)
            ? new(false, Reason: "The serving node did not authorize this request's inference operation or media.") :
            await LocalPlacementStateAsync(check.Shape, check.Deployment, cancellation);
    }

    private async Task<PlacementCheckReply> LocalPlacementStateAsync(InferenceShape shape, string deployment, CancellationToken cancellation)
    {
        if (serving.Draining)
            return new(false, Reason: "The serving node is draining for maintenance.");
        if (providers.Placement(shape, deployment, out var refusal) is not { } placement)
            return new(false, Reason: refusal);
        if (placement.Model is { Busy: false, Instance.Busy: true } && providers.Resources?.BenchmarkOccupiesSlot != true &&
            !serving.HasConflictingWork(placement))
        {
            await providers.RefreshRoutingOccupancyAsync(placement.Model, cancellation);
            if (serving.Draining)
                return new(false, Reason: "The serving node is draining for maintenance.");
            if (providers.Placement(shape, deployment, out refusal) is not { } updated)
                return new(false, Reason: refusal);
            placement = updated;
        }
        var benchmark = providers.Resources?.BenchmarkOccupiesSlot == true;
        var conflict = serving.HasConflictingWork(placement);
        var busy = benchmark || conflict || placement.Model.Busy || placement.Model.Instance?.Busy == true;
        var displaces = providers.WouldDisplace(placement);
        var reason = benchmark ? "A local benchmark occupies serving capacity."
            : conflict ? "An admitted request reserves conflicting provider resources."
            : placement.Model.Busy ? "This deployment has ongoing or unsettled work."
            : placement.Model.Instance?.Busy == true ? "The provider reported the target instance busy."
            : displaces ? "The load requires releasing a resident deployment." : null;
        return new(true, busy, displaces, serving.Counts.Running > 0 || providers.View.Models.Any(model => model.Busy || model.Instance?.Busy == true),
            shape.OutputExceedsContext(placement.Model.ContextSource, placement.Model.Context), placement.Model.Instance is not null,
            placement.Model.PlacementEpoch, reason);
    }

    private static bool AllowsMedia(InferenceAccess access, InferenceShape shape) =>
        (!(shape.Inputs.Contains("image") || shape.Inputs.Contains("video")) || access.Allows(InferenceScope.ImageInput)) &&
        (shape.Operation == InferenceOperation.Transcription || !shape.Inputs.Contains("audio") || access.Allows(InferenceScope.AudioInput));

    private async Task ReceiveAttemptAsync(InferenceOperation operation, HttpContext context)
    {
        var received = clock.GetUtcNow();
        var forward = Decode<ForwardTicket>(context.Request.Headers[AttemptHeader].ToString());
        if (forward is not { Valid: true })
        {
            await ReplyAsync(context, new(AttemptState.Rejected, 400, "The forwarded attempt metadata is invalid."));
            return;
        }
        if (!Ready)
        {
            await ReplyAsync(context, new(AttemptState.Rejected, 503, "The serving node is reconciling network authority."));
            return;
        }
        if (forward.ServingEpoch != schedulingEpoch)
        {
            await ReplyAsync(context, new(AttemptState.Rejected, 503, "The serving Mango process changed before submission."));
            return;
        }
        using var lease = AcquireLease(forward.Key ?? Guid.Empty, null, operation, out var status, forwarded: true);
        if (lease is null)
        {
            if (forward.Key is { } id && !Snapshot.Keys.ContainsKey(id))
                status = 503;
            await ReplyAsync(context, new(AttemptState.Rejected, status, "The serving node rejected the forwarded authority."));
            return;
        }
        context.Items[typeof(InferenceAccess)] = lease.Access;
        InferenceSource.Set(context, forward.Source ?? InferenceSource.Unknown);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping.Token, lease.Access.Cancelled);
        var allowed = Math.Clamp(QueueWaitSeconds * 1000 - forward.AgeMilliseconds, 0, forward.RemainingMilliseconds);
        var ticket = new AttemptTicket(forward.Request, forward.Attempt, forward.Key, forward.Deployment,
            received.AddMilliseconds(-forward.AgeMilliseconds), received.AddMilliseconds(allowed), forward.Session, schedulingEpoch,
            forward.Source, forward.LogGeneration, forward.TryOtherHost,
            forward.PreferMilliseconds > 0 ? received.AddMilliseconds(Math.Min(allowed, forward.PreferMilliseconds)) : null,
            forward.ContextRejections);
        context.Response.OnStarting(() =>
        {
            if (context.Items[typeof(ServingQueue)] is string epoch)
                context.Response.Headers[EpochHeader] = epoch;
            return Task.CompletedTask;
        });
        AttemptReply result;
        try
        {
            if (providers.Resources is { } resources)
                await resources.ClientArrivedAsync(cancellation.Token);
            using var payload = await providers.ReadInferenceAsync(operation, context, cancellation.Token);
            result = await SubmitLocalAsync(AuthenticatedNode(context), ticket, payload, lease.Access, context, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!context.RequestAborted.IsCancellationRequested)
                await ReplyAsync(context, new(AttemptState.Uncertain, 401, "Forwarded inference authority ended."));
            return;
        }
        catch (BadHttpRequestException error)
        {
            result = new(AttemptState.Rejected, error.StatusCode, "The forwarded inference body is invalid or too large.");
        }
        catch (ProviderFailure error)
        {
            result = new(AttemptState.Rejected, error.Status == 429 ? 503 : error.Status, error.Message);
        }
        if (result.State != AttemptState.Completed)
            await ReplyAsync(context, result);
    }

    private static async Task ReplyAsync(HttpContext context, AttemptReply result)
    {
        if (context.RequestAborted.IsCancellationRequested)
            return;
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }
        context.Response.StatusCode = result.Status;
        context.Response.Headers[AttemptErrorHeader] = "1";
        await context.Response.WriteAsJsonAsync(result, Json, context.RequestAborted);
    }

    private IEnumerable<Uri> InferenceOrigins(Guid node) =>
        Snapshot.Nodes.TryGetValue(node, out var peer) && !peer.Removed ? Origins(peer).Distinct() : [];

    internal async Task<AttemptReply> SubmitPeerAsync(Guid destination, AttemptTicket ticket, TimeSpan elapsed,
        TimeSpan remaining, InferenceRequest payload, HttpContext context, CancellationToken cancellation)
    {
        var current = Snapshot;
        if (!Ready || current.Self is null || current.Records.Identity is null || current.Token is null ||
            DeviceChanged(current) || !current.Nodes.TryGetValue(destination, out var peer) || peer.Removed || Incompatible(destination))
            return new(AttemptState.Rejected, 503, "The selected peer is no longer eligible.");
        var started = clock.GetTimestamp();
        var attempted = false;
        foreach (var origin in Origins(peer).Distinct())
        {
            var spent = clock.GetElapsedTime(started);
            if ((remaining - spent).TotalMilliseconds < 1)
                break;
            attempted = true;
            if (await SubmitToOriginAsync(current, peer, origin, ticket, elapsed + spent, remaining - spent,
                payload, context, cancellation) is { } result)
                return result;
        }
        if (attempted)
            RecordContact(destination, false, null);
        return new(AttemptState.Rejected, 503, "The selected peer could not be reached within the queue deadline.", Unreachable: true);
    }

    private async Task<AttemptReply?> SubmitToOriginAsync(PeerSnapshot current, PeerNode peer, Uri origin, AttemptTicket ticket,
        TimeSpan elapsed, TimeSpan remaining, InferenceRequest payload, HttpContext context, CancellationToken cancellation)
    {
        var metadata = new ForwardTicket(ticket.Request, ticket.Attempt, ticket.Key, ticket.Deployment,
            (int)elapsed.TotalMilliseconds, (int)remaining.TotalMilliseconds, ticket.Session, ticket.ServingEpoch, ticket.Source,
            ticket.LogGeneration, ticket.TryOtherHost, ticket.PreferUntil is { } prefer
                ? (int)Math.Clamp((prefer - clock.GetUtcNow()).TotalMilliseconds, 0, Math.Min(remaining.TotalMilliseconds, WarmWaitMilliseconds)) : 0,
            ticket.ContextRejections);
        using var body = new TrackedSubmission(payload.CreateBody());
        var receivedHeaders = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"{PeerRoot}inference/{payload.Operation}")) { Content = body };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.Token);
            request.Headers.Add(NodeHeader, current.Self!.Id.ToString("N"));
            request.Headers.Add(NetworkHeader, current.Records.Identity!.Id.ToString("N"));
            request.Headers.Add(DigestHeader, current.AdvertiseDigest(contacts.GetValueOrDefault(peer.Id)?.Digest));
            request.Headers.Add(RevisionHeader, current.Latest.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add(ReleaseHeader, Release.Wire);
            request.Headers.Add(AttemptHeader, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata, Json)));
            Interlocked.Increment(ref submissions);
            var sent = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await inferenceHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            receivedHeaders = true;
            if (Header(response, NodeHeader) != peer.Id.ToString("N") || Header(response, NetworkHeader) != current.Records.Identity.Id.ToString("N"))
                return await StopPeerAsync(current, peer, ticket, remaining);
            var releaseWire = Header(response, ReleaseHeader);
            if (!ObserveRelease(peer.Id, releaseWire))
                return response.StatusCode == HttpStatusCode.UpgradeRequired
                    ? new(AttemptState.Rejected, 503, "The selected peer uses an incompatible Mango protocol window.")
                    : await StopPeerAsync(current, peer, ticket, remaining);
            var digest = Header(response, DigestHeader);
            RecordContact(peer.Id, true, digest);
            QueueMismatch(peer.Id, digest);
            if (response.StatusCode == HttpStatusCode.Conflict && Header(response, AttemptErrorHeader) is null)
            {
                var notice = await response.Content.ReadFromJsonAsync<PeerNotice>(Json, cancellation);
                if (notice is not null)
                    await ApplyNoticeAsync(notice, cancellation);
                return new(AttemptState.Rejected, 503, "The selected peer rejected the network generation.");
            }
            if (Updates is { } updates && releaseWire != Release.Wire && MangoRelease.Parse(releaseWire) is { } advertised &&
                (response.IsSuccessStatusCode || Header(response, AttemptErrorHeader) == "1"))
                context.Response.OnCompleted(() =>
                {
                    updates.ObservePeerVersion(advertised);
                    return Task.CompletedTask;
                });
            if (!response.IsSuccessStatusCode)
            {
                if (Header(response, AttemptErrorHeader) == "1" &&
                    await response.Content.ReadFromJsonAsync<AttemptReply>(Json, cancellation) is { } failure)
                    return failure;
                return await StopPeerAsync(current, peer, ticket, remaining);
            }
            var target = context.Response;
            target.StatusCode = (int)response.StatusCode;
            target.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            target.Headers.CacheControl = "no-store";
            var output = new InferenceOutput(context, payload.Operation, payload.Alias);
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var metrics = payload.MeasureOutput(sent, mediaType);
            var events = payload.Operation == InferenceOperation.Chat && mediaType == "text/event-stream"
                ? new InferenceRequest.InferenceEvents(metrics, interpretErrors: false) : null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            await output.CopyAsync(stream, metrics, events, cancellation);
            if (events is { Completed: false })
                return await StopPeerAsync(current, peer, ticket, remaining);
            metrics.Complete();
            await output.CompleteAsync(cancellation);
            return new(AttemptState.Completed, 200, Epoch: Header(response, EpochHeader));
        }
        catch (Exception error) when (!receivedHeaders && !body.WritingStarted &&
            error is (HttpRequestException or OperationCanceledException))
        {
            cancellation.ThrowIfCancellationRequested();
            // Only a failed send before body serialization can try another address.
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return await StopPeerAsync(current, peer, ticket, remaining);
        }
    }

    private async Task<AttemptReply> StopPeerAsync(PeerSnapshot current, PeerNode peer, AttemptTicket ticket,
        TimeSpan remaining)
    {
        Interlocked.Increment(ref stopQueries);
        try
        {
            // A fence covers the original submission's remaining duration even if the control arrives before its body.
            var fence = (int)Math.Clamp(remaining.TotalMilliseconds, 0, MaxQueueMilliseconds);
            var reply = await SendAsync<AttemptReply>(current, peer, "inference/control", new AttemptControl(ticket.Attempt, fence, ticket.ServingEpoch),
                stopping.Token, refresh: true, timeout: TimeSpan.FromSeconds(7));
            if (reply?.Body is { State: AttemptState.Rejected or AttemptState.Stopped or AttemptState.Failed } result)
                return result;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        return new(AttemptState.Uncertain, 502, "Mango could not confirm that the remote inference stopped.");
    }

    private async Task YieldWaitingAttemptAsync(Guid destination, AttemptTicket ticket, CancellationTokenSource responseWait)
    {
        try
        {
            var remaining = ticket.QueueUntil - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return;
            var current = Snapshot;
            AttemptReply? result = null;
            if (destination == current.Self?.Id)
                result = await serving.StatusAsync(destination, ticket.Attempt, ticket.QueueUntil, stopping.Token, waitingOnly: true);
            else if (current.Nodes.TryGetValue(destination, out var peer))
                result = (await SendAsync<AttemptReply>(current, peer, "inference/yield",
                    new AttemptControl(ticket.Attempt, (int)Math.Clamp(remaining.TotalMilliseconds, 0, MaxQueueMilliseconds), ticket.ServingEpoch),
                    stopping.Token, timeout: TimeSpan.FromSeconds(7), recordContact: false))?.Body;
            // Missing support, running work and uncertain ownership all keep the
            // original transport alive. Only a settled yield permits rerouting.
            if (result is { State: AttemptState.Rejected or AttemptState.Stopped or AttemptState.Failed })
                CancelResponseWait(responseWait);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static T? Decode<T>(string value) where T : class
    {
        if (value.Length is 0 or > 4096)
            return null;
        try { return JsonSerializer.Deserialize<T>(Convert.FromBase64String(value), Json); }
        catch (Exception error) when (error is FormatException or JsonException) { return null; }
    }
}
