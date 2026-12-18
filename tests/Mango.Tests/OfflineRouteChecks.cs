using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Mango.Host;
using Mango.Logging;
using Mango.Peers;
using Mango.Providers;
using Mango.Scheduling;
using Microsoft.AspNetCore.Http;

internal static class OfflineRouteChecks
{
    public static async Task RunAsync(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "offline-routing")).FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings());
        await using var providers = new ProviderCatalog(directory);
        await providers.InitializeAsync();
        var clock = new ProviderRecoveryChecks.MaintenanceClock();
        using var handler = new Handler();
        await using var network = new PeerNetwork(directory, 53781, providers, settings, time: clock,
            build: new("0.0.54", 1), peerHandler: handler);
        await network.InitializeAsync();
        void Field(string name, object value) => typeof(PeerNetwork).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(network, value);
        Field("tailnet", new TailnetStatus("fixture-local", [IPAddress.Parse("100.64.0.1")], [], "fixture"));
        Field("bound", new[] { IPAddress.Parse("100.64.0.1") });
        var created = await network.CreateAsync(new("offline fixture", "fixture routing password"), default);
        Field("ready", true);
        var exact = Guid.NewGuid();
        var alias = Guid.NewGuid();
        var revision = created.Identity.Generation;
        const string name = "qwen4-35b-a3b";
        ObservedDeployment Model(string id, string native, string? effectiveAlias) => new(id, native, null, null,
            ["text"], ["text"], [InferenceOperation.Chat], 8192, null, true, false, null, 1, null, "fixture",
            LocallyAvailable: true, EffectiveAlias: effectiveAlias, EffectiveRatings: [], ProviderIdentifiers: [native]);
        var exactModel = Model(new string('A', 64), name, null);
        var aliasModel = Model(new string('B', 64), "qwen4-35b-a3b-ud-iq4_xs", name);
        var epoch = Guid.NewGuid().ToString("N");
        var records = network.Snapshot.Records with { Identity = created.Identity,
            Nodes = [network.Snapshot.Self!, new(exact, "exact-device", "stale exact", "http://100.64.0.2:53781", revision, revision, PeerCredentials.Digest(PeerCredentials.Secret())),
                new(alias, "alias-device", "ready alias", "http://100.64.0.3:53781", revision, revision, PeerCredentials.Digest(PeerCredentials.Secret()))],
            Models = [new($"{exact:N}/{exactModel.Id}", exact, exactModel.Id, revision, null, []),
                new($"{alias:N}/{aliasModel.Id}", alias, aliasModel.Id, revision, name, [])],
            Catalogs = [new(exact, revision, "stale exact", LocalRole.Contributor, [exactModel], SchedulingEpoch: epoch),
                new(alias, revision, "ready alias", LocalRole.Contributor, [aliasModel], SchedulingEpoch: epoch)] };
        Field("snapshot", new PeerSnapshot(network.Snapshot.Disk with { Records = records }, network.Snapshot.Token));
        var offline = true;
        string? aliasInstance = null;
        var aliasBusy = false;
        var aliasSwap = false;
        var delayAlias = false;
        var warmWait = 0;
        var ineligible = false;
        var busy = false;
        var dropsBeforeBody = false;
        var uncertain = false;
        var failedLoad = false;
        var stalled = false;
        var confirmStop = false;
        var yieldRunning = false;
        var yieldUnsupported = false;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopChecks = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarded = new List<(Guid Request, int Age, int Remaining)>();
        var exactProbes = 0;
        var executions = new List<Guid>();
        var offers = new List<UpdateOffer>();
        handler.Respond = async (request, cancellation) =>
        {
            var node = request.RequestUri!.Host == "100.64.0.2" ? exact : alias;
            if (node == exact) exactProbes++;
            if (node == exact && offline) throw new HttpRequestException("fixture offline");
            var path = request.RequestUri.AbsolutePath;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add(PeerNetwork.NodeHeader, node.ToString("N"));
            response.Headers.Add(PeerNetwork.NetworkHeader, created.Identity.Id.ToString("N"));
            response.Headers.Add("Mango-Release", "0.0.53/1");
            if (path.EndsWith("/ping")) response.StatusCode = HttpStatusCode.NoContent;
            else if (path.EndsWith("/update"))
            {
                var offer = (await request.Content!.ReadFromJsonAsync<UpdateOffer>(PeerNetwork.Json))!;
                offers.Add(offer);
                response.Content = JsonContent.Create(new UpdateReply(offer.DelaySeconds is null ? "Eligible" : "Queued"),
                    options: PeerNetwork.Json);
            }
            else if (path.EndsWith("/eligible"))
                response.Content = JsonContent.Create(new PlacementCheckReply(node != exact || !ineligible, Busy: node == exact ? busy : aliasBusy,
                    Displaces: node == alias && aliasSwap,
                    Loaded: node == alias && aliasInstance is not null, PlacementEpoch: node == alias ? aliasInstance : null,
                    Reason: node == exact && ineligible ? "The fixture refused this request's structured response." : null),
                    options: PeerNetwork.Json);
            else if (path.EndsWith("/control") || path.EndsWith("/yield"))
            {
                if (path.EndsWith("/yield") && yieldUnsupported)
                {
                    response.StatusCode = HttpStatusCode.NotFound;
                    return response;
                }
                stopChecks++;
                if (!confirmStop) throw new HttpRequestException("fixture uncertain owner");
                response.Content = JsonContent.Create(new AttemptReply(path.EndsWith("/yield") && yieldRunning
                    ? AttemptState.Running : AttemptState.Stopped), options: PeerNetwork.Json);
            }
            else if (path.EndsWith("/Chat"))
            {
                if (node == exact && dropsBeforeBody) throw new HttpRequestException("fixture disconnected before submission");
                await request.Content!.CopyToAsync(Stream.Null);
                executions.Add(node);
                using var ticket = JsonDocument.Parse(Convert.FromBase64String(request.Headers.GetValues("Mango-Attempt").Single()));
                var fields = ticket.RootElement;
                warmWait = fields.GetProperty("preferMilliseconds").GetInt32();
                if (node == alias && aliasInstance is not null)
                {
                    response.Headers.Add("Mango-Placement", aliasInstance);
                    if (delayAlias) clock.Advance(TimeSpan.FromSeconds(20));
                }
                forwarded.Add((fields.GetProperty("request").GetGuid(), fields.GetProperty("ageMilliseconds").GetInt32(),
                    fields.GetProperty("remainingMilliseconds").GetInt32()));
                if (node == exact && failedLoad)
                {
                    response.StatusCode = HttpStatusCode.Conflict;
                    response.Headers.Add("Mango-Attempt-Result", "1");
                    response.Content = JsonContent.Create(new AttemptReply(AttemptState.Rejected, 409,
                        "The fixture could not bind its private port.", LoadFailed: true), options: PeerNetwork.Json);
                    return response;
                }
                if (node == exact && stalled)
                {
                    started.TrySetResult();
                    await resume.Task.WaitAsync(cancellation);
                }
                if (uncertain) throw new HttpRequestException("fixture lost after execution");
                response.Content = new StringContent("{\"id\":\"route-pass\"}", Encoding.UTF8, "application/json");
            }
            else response.StatusCode = HttpStatusCode.NoContent;
            return response;
        };
        async Task<LogRouting?> Chat(string? session = null, Guid? key = null)
        {
            var context = new DefaultHttpContext();
            context.Items[typeof(InferenceAccess)] = new InferenceAccess(key, null, [InferenceScope.Chat], KeyPriority.Normal, default);
            if (session is not null) context.Request.Headers["Mango-Session"] = session;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"model\":\"" + name + "\",\"messages\":[{\"role\":\"user\",\"content\":\"fixture\"}]}"));
            context.Response.Body = new MemoryStream();
            var capture = new LogCapture(network.Logs, network.Logs.Configuration, context)
            {
                Entry = new(Guid.NewGuid(), LogKind.Request, clock.GetUtcNow(), network.Snapshot.Self!.Id, "fixture ingress")
            };
            await capture.RunAsync(() => network.RouteAsync(InferenceOperation.Chat, context, default));
            return capture.Entry.Routing;
        }
        await Chat();
        Check(executions.SequenceEqual([alias]), "offline exact falls back to ready alias with one execution");
        var probes = exactProbes;
        await Chat();
        await Chat();
        Check(exactProbes == probes && executions.SequenceEqual([alias, alias, alias]), "later requests skip known offline exact");
        offline = false;
        clock.Advance(TimeSpan.FromSeconds(11));
        await Chat();
        await Chat();
        Check(executions.Last() == exact, "successful recovery restores exact precedence");
        busy = true;
        await Chat();
        Check(executions.Last() == alias, "an idle alias takes an independent request before a busy exact worker");
        busy = false;
        ineligible = true;
        var loggedRoute = await Chat();
        Check(executions.Last() == alias, "ineligible exact exposes valid alias");
        Check(loggedRoute is { Valid: true, End: not null } && loggedRoute.Decisions.Any(decision =>
            decision.Node == exact && decision.Stage == "Placement probe" && decision.Reason.Contains("fixture refused", StringComparison.Ordinal)) &&
            loggedRoute.Decisions.Any(decision => decision.Node == alias && decision.Stage == "Selected"),
            "routing logs retain the rejected peer's stated reason and the selected alias");
        ineligible = false;
        dropsBeforeBody = true;
        var submissions = executions.Count;
        await Chat();
        Check(executions.Count == submissions + 1 && executions.Last() == alias, "connection loss after probing falls back before any body is sent");
        dropsBeforeBody = false;
        clock.Advance(TimeSpan.FromSeconds(11));
        await Chat();
        uncertain = true;
        var before = executions.Count;
        try { await Chat(); throw new InvalidOperationException("expected uncertain result"); }
        catch (ProviderFailure error) when (error.Status == 502) { }
        Check(executions.Count == before + 1 && executions.Last() == exact, "uncertain owner never duplicates onto alias");
        uncertain = false;
        typeof(PeerNetwork).GetMethod("RecordContact", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(network, [exact, true, null]);
        failedLoad = true;
        before = executions.Count;
        var loadFailure = await Chat();
        Check(executions.Skip(before).SequenceEqual([exact, alias]) && loadFailure!.Decisions.Any(decision =>
            decision.Stage == "Attempt result" && decision.Reason.Contains("private port", StringComparison.Ordinal)),
            "a confirmed pre-start 409 immediately tries the eligible alternate and explains why");
        before = executions.Count;
        await Chat();
        Check(executions.Skip(before).SequenceEqual([alias]), "a recent hard load failure moves new requests to the healthy alternate");
        failedLoad = false;
        clock.Advance(TimeSpan.FromSeconds(161));
        before = executions.Count;
        var priorStopChecks = stopChecks;
        stalled = true;
        aliasSwap = true;
        confirmStop = true;
        var routed = Chat();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(60));
        var routedLog = await routed.WaitAsync(TimeSpan.FromSeconds(5));
        Check(executions.Skip(before).SequenceEqual([exact, alias]) && stopChecks >= priorStopChecks + 1 &&
            forwarded[^2].Request == forwarded[^1].Request && forwarded[^1].Age == 60_000 &&
            forwarded[^1].Remaining == forwarded[^2].Remaining - 60_000 &&
            routedLog!.Decisions.Any(decision => decision.Reason.Contains("no response progress", StringComparison.Ordinal)),
            "a stalled attempt is fenced before reroute to an alternate requiring a swap and preserves the original deadline");
        yieldRunning = true;
        clock.Advance(TimeSpan.FromSeconds(161));
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        before = executions.Count;
        routed = Chat();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(100);
        Check(!routed.IsCompleted && executions.Skip(before).SequenceEqual([exact]),
            "running inference is not cancelled or duplicated by a queue progress watchdog");
        resume.TrySetResult();
        await routed.WaitAsync(TimeSpan.FromSeconds(5));
        yieldRunning = false;
        yieldUnsupported = true;
        clock.Advance(TimeSpan.FromSeconds(161));
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        before = executions.Count;
        routed = Chat();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(100);
        Check(!routed.IsCompleted && executions.Skip(before).SequenceEqual([exact]),
            "a 0.0.53 peer without queue-only yield support retains ownership without replay");
        resume.TrySetResult();
        await routed.WaitAsync(TimeSpan.FromSeconds(5));
        yieldUnsupported = false;
        stalled = false;
        aliasSwap = false;
        typeof(PeerNetwork).GetMethod("RecordContact", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(network, [exact, false, null]);
        var candidates = typeof(PeerNetwork).GetMethod("Candidates", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var embedding = new InferenceShape(name, InferenceOperation.Embeddings, ["text"], false, false, 1, 0, 0, 1, 1, null, null);
        var catalog = records.Catalogs.Select(row => row with { Models = row.Models.Select(model => model with
        {
            Operations = [InferenceOperation.Embeddings], EmbeddingDimensions = 1024,
            EmbeddingSpace = row.Node == exact ? "exact-space" : "other-space"
        }).ToArray() }).ToArray();
        Field("snapshot", new PeerSnapshot(network.Snapshot.Disk with { Records = records with { Catalogs = catalog } }, network.Snapshot.Token));
        Check(((PlacementChoice[])candidates.Invoke(network, [embedding, null])!).Length == 0,
            "offline exact embedding cannot silently switch vector spaces");
        catalog = catalog.Select(row => row with { Models = row.Models.Select(model => model with { EmbeddingSpace = "exact-space" }).ToArray() }).ToArray();
        Field("snapshot", new PeerSnapshot(network.Snapshot.Disk with { Records = records with { Catalogs = catalog } }, network.Snapshot.Token));
        Check(((PlacementChoice[])candidates.Invoke(network, [embedding, null])!).Length == 1,
            "compatible embedding space permits reachable alias fallback");
        using var updates = new ManagedUpdates(directory, "", settings, network, false);
        network.Updates = updates;
        network.ObserveRelease(exact, "0.0.48/1");
        await network.OfferReturningPeerUpdateAsync(exact);
        network.ObserveRelease(exact, "0.0.48/1");
        await network.OfferReturningPeerUpdateAsync(exact);
        network.ObserveRelease(alias, "0.0.48/2");
        await network.OfferReturningPeerUpdateAsync(alias);
        Check(offers.SequenceEqual([new UpdateOffer("0.0.54"), new UpdateOffer("0.0.54", 15)]),
            "returning compatible peers receive one verification and queue offer per retry window");
        network.ObserveRelease(alias, network.Release.Wire);
        Field("snapshot", new PeerSnapshot(network.Snapshot.Disk with { Records = records }, network.Snapshot.Token));
        typeof(PeerNetwork).GetMethod("RecordContact", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(network, [exact, true, null]);
        clock.Advance(TimeSpan.FromMinutes(6));
        aliasInstance = Guid.NewGuid().ToString("N");
        var agentKey = Guid.NewGuid();
        busy = delayAlias = true;
        for (var turn = 0; turn < 3; turn++) await Chat("agent", agentKey);
        Check(executions.TakeLast(3).All(node => node == alias), "a busy native match allows an exchange on the alias");
        busy = delayAlias = false;
        await Chat("agent", Guid.NewGuid());
        Check(executions.Last() == exact, "another key with the same session name starts independently");
        aliasBusy = true;
        await Chat("agent", agentKey);
        Check(executions.Last() == alias && warmWait == 5000,
            "a warm alias gets a bounded wait even after long turns and native recovery");
        aliasBusy = false;
        await Chat("agent", agentKey);
        Check(executions.Last() == alias, "the original loaded alias retains the session ahead of the native match");
        clock.Advance(TimeSpan.FromMinutes(5));
        await Chat("agent", agentKey);
        Check(executions.Last() == exact, "the cache preference expires five minutes after the last completion");
        busy = true;
        await Chat("reload", agentKey);
        aliasInstance = Guid.NewGuid().ToString("N");
        busy = false;
        await Chat("reload", agentKey);
        Check(executions.TakeLast(2).SequenceEqual([alias, exact]), "a replaced instance does not inherit cache affinity");
        Console.WriteLine("Offline exact/alias, recovery, eligibility, single-owner routing and reconnect update checks passed.");
    }
    private static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond = null!;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Respond(request, cancellation);
    }
}
