using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;
using Microsoft.AspNetCore.Http;

internal static partial class PeerChecks
{
    public static async Task CheckLeechIdleAsync(string root)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "leech-idle")).FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(path, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings());
        var clock = new ProviderRecoveryChecks.MaintenanceClock();
        await using var providers = new ProviderCatalog(path, time: clock);
        await providers.InitializeAsync();
        var address = IPAddress.Parse("100.64.0.1");
        var interval = TimeSpan.FromMinutes(5);
        var status = new TailnetStatus("leech-fixture", [address], [], "Connected");
        var reads = 0;
        var binds = 0;
        var calls = 0;
        var pushes = 0;
        var pings = 0;
        using var handler = new RecoveryHandler();
        await using var network = new PeerNetwork(path, PeerLimits.DefaultPort, providers, settings, _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(Volatile.Read(ref status));
        }, time: clock, startListener: (addresses, cancellation) =>
        {
            Interlocked.Increment(ref binds);
            return BindFixtureAsync(addresses, cancellation);
        }, peerHandler: handler, healthyTransportPollInterval: OperatingSystem.IsMacOS() ? null : interval);
        await network.InitializeAsync();
        await network.RefreshTransportAsync(default);
        var created = await network.CreateAsync(new("Simulated leech", Password), default);
        var revision = created.Identity.Generation;
        var others = Enumerable.Range(2, 20).Select(index =>
            new PeerNode(Guid.NewGuid(), $"peer-{index}", $"Peer {index}", $"http://100.64.0.{index}:53781",
                revision, revision, PeerCredentials.Digest(PeerCredentials.Secret())))
            .ToDictionary(node => node.Address);
        var catalogs = others.Values.Select(node => new NodeCatalog(node.Id, revision, node.Name, LocalRole.Contributor,
            Enumerable.Range(0, 5).Select(index => new ObservedDeployment($"model-{index}", $"Model {index}", null, "fixture",
                ["text"], ["text"], [InferenceOperation.Chat], 2048, LimitSource.Reported, true, true, null, 1, null, "fixture",
                LocallyAvailable: true)).ToArray())).ToArray();
        await network.MergeAsync(NetworkRecords.Empty with
        {
            Identity = created.Identity, Nodes = others.Values.ToArray(), Catalogs = catalogs,
            Models = catalogs.SelectMany(catalog => catalog.Models.Select(model => new SharedModel(
                PeerValidation.ModelId(catalog.Node, model.Id), catalog.Node, model.Id, revision,
                $"remote-{catalog.Node:N}-{model.Id}", []))).ToArray()
        }, default);
        handler.Respond = (request, _) =>
        {
            var peer = others[request.RequestUri!.GetLeftPart(UriPartial.Authority)];
            var reply = new HttpResponseMessage(HttpStatusCode.NoContent);
            reply.Headers.Add(PeerNetwork.NodeHeader, peer.Id.ToString("N"));
            reply.Headers.Add(PeerNetwork.NetworkHeader, created.Identity.Id.ToString("N"));
            reply.Headers.Add(PeerNetwork.ReleaseHeader, network.Release.Wire);
            reply.Headers.Add(PeerNetwork.DigestHeader, network.Snapshot.Digest);
            Interlocked.Increment(ref calls);
            if (request.RequestUri.AbsolutePath == "/peer/push")
                Interlocked.Increment(ref pushes);
            if (request.RequestUri.AbsolutePath == "/peer/ping")
                Interlocked.Increment(ref pings);
            return Task.FromResult(reply);
        };

        using var lifetime = new CancellationTokenSource();
        var worker = network.RunAsync(lifetime.Token, refreshTransport: false);
        try
        {
            await Eventually(() => network.Ready && Volatile.Read(ref pushes) >= others.Count && clock.HasTimer(interval),
                "the leech completes startup reconciliation and publishes its catalog");
            var before = Volatile.Read(ref calls);
            var startupReads = Volatile.Read(ref reads);
            for (var tick = 1; tick <= 3; tick++)
            {
                clock.Advance(interval);
                await Eventually(() => Volatile.Read(ref reads) == startupReads + tick && clock.HasTimer(interval),
                    "the simulated transport timer fires and rearms");
            }
            var idleCalls = Volatile.Read(ref calls) - before;
            Check(idleCalls == 0 && Volatile.Read(ref binds) == 1 && providers.View.Endpoints.Length == 0 &&
                providers.View.Models.Length == 0 && providers.Resources is null,
                "simulated leech idle performs only local transport checks");
            Console.WriteLine($"Simulated 15 minutes with {others.Count} peers and {catalogs.Sum(catalog => catalog.Models.Length)} deployments. " +
                $"Peer HTTP calls={idleCalls}, local Tailscale checks={Volatile.Read(ref reads) - startupReads}, new binds={binds - 1}.");

            Volatile.Write(ref status, new(null, [], [], "Status timed out", [address]));
            clock.Advance(interval);
            await Eventually(() => Volatile.Read(ref reads) == startupReads + 4 && clock.HasTimer(interval),
                "the timer retries a failed status read");
            Check(network.Ready && Volatile.Read(ref binds) == 1, "the verified listener survives a status failure");
            Volatile.Write(ref status, status with { InterfaceAddressesOnReadFailure = [] });
            clock.Advance(interval);
            var retry = TimeSpan.FromSeconds(3);
            await Eventually(() => clock.HasTimer(retry), "loss of the verified interface switches to fast recovery");
            Volatile.Write(ref status, new("leech-fixture", [address], [], "Reconnected"));
            clock.Advance(retry);
            await Eventually(() => Volatile.Read(ref binds) == 2 && network.Ready && clock.HasTimer(interval),
                "the returning interface rebinds and reconciles");
            var reconciled = Volatile.Read(ref pings);
            clock.Advance(TimeSpan.FromHours(24));
            await Eventually(() => Volatile.Read(ref pings) >= reconciled + others.Count,
                "daily reconciliation still contacts the enrolled peers");
            Console.WriteLine("Simulated status failure, interface loss and recovery, and daily reconciliation passed.");
        }
        finally
        {
            await lifetime.CancelAsync();
            await worker;
        }
        await CheckPeerDigestHintsAsync(Path.Combine(root, "peer-digest-hints"));
    }

    private static async Task CheckPeerDigestHintsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var clock = new ProviderRecoveryChecks.MaintenanceClock();
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings());
        await using var providers = new ProviderCatalog(directory, time: clock);
        await providers.InitializeAsync();
        var address = IPAddress.Parse("100.64.0.1");
        using var handler = new RecoveryHandler();
        await using var network = new PeerNetwork(directory, PeerLimits.DefaultPort, providers, settings,
            _ => Task.FromResult(new TailnetStatus("digest-fixture", [address], [], "Connected")), time: clock,
            startListener: BindFixtureAsync, peerHandler: handler);
        await network.InitializeAsync();
        await network.RefreshTransportAsync(default);
        var identity = (await network.CreateAsync(new("Digest fixture", Password), default)).Identity;
        var peers = Enumerable.Range(2, 5).Select(index => new PeerNode(Guid.NewGuid(), $"peer-{index}", $"Peer {index}",
            $"http://100.64.0.{index}:53781", identity.Generation, identity.Generation, PeerCredentials.Digest(PeerCredentials.Secret())))
            .ToDictionary(peer => peer.Address);
        await network.MergeAsync(NetworkRecords.Empty with { Identity = identity, Nodes = peers.Values.ToArray() }, default);
        var unix = new JsonSerializerOptions(PeerNetwork.Json) { NewLine = "\n" };
        var windows = new JsonSerializerOptions(PeerNetwork.Json) { NewLine = "\r\n" };
        static string Digest(PeerSnapshot snapshot, JsonSerializerOptions options) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { snapshot.Records.Identity, snapshot.Versions }, options)));
        Check(network.Snapshot.Digest == Digest(network.Snapshot, windows) &&
            network.Snapshot.Digest != Digest(network.Snapshot, unix) && network.Snapshot.MatchesDigest(Digest(network.Snapshot, unix)),
            "canonical digest preserves the old Windows format and accepts the old Unix format");
        var mismatched = PeerCredentials.Secret();
        var publishCount = 0;
        var checkStale = 0;
        var rounds = 0;
        var calls = 0;
        var pullFromPingOnly = 0;
        var pingOnly = peers.Values.Last();
        handler.Respond = (request, _) =>
        {
            var peer = peers[request.RequestUri!.GetLeftPart(UriPartial.Authority)];
            var route = request.RequestUri.AbsolutePath;
            var snapshot = network.Snapshot;
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            switch (route)
            {
                case "/peer/push": Interlocked.Increment(ref publishCount); break;
                case "/peer/versions":
                    response.StatusCode = HttpStatusCode.OK;
                    response.Content = JsonContent.Create(new PeerVersions(snapshot.Versions), options: PeerNetwork.Json);
                    break;
                case "/peer/pull":
                    response.StatusCode = HttpStatusCode.OK;
                    response.Content = JsonContent.Create(NetworkRecords.Empty with { Identity = identity }, options: PeerNetwork.Json);
                    if (peer.Id == pingOnly.Id) Interlocked.Increment(ref pullFromPingOnly);
                    Interlocked.Increment(ref rounds);
                    break;
            }
            response.Headers.Add(PeerNetwork.NodeHeader, peer.Id.ToString("N"));
            response.Headers.Add(PeerNetwork.NetworkHeader, identity.Id.ToString("N"));
            response.Headers.Add(PeerNetwork.ReleaseHeader, network.Release.Wire);
            response.Headers.Add(PeerNetwork.DigestHeader, Volatile.Read(ref checkStale) == 0 ? Digest(snapshot, unix) : mismatched);
            Interlocked.Increment(ref calls);
            return Task.FromResult(response);
        };

        void Observe(PeerNode peer, string route, string digest)
        {
            var request = new DefaultHttpContext().Request;
            request.Path = route;
            request.Headers[PeerNetwork.DigestHeader] = digest;
            network.ObservePeer(peer.Id, request);
        }

        using var lifetime = new CancellationTokenSource();
        var worker = network.RunAsync(lifetime.Token, refreshTransport: false);
        try
        {
            await Eventually(() => network.Ready && Volatile.Read(ref calls) >= peers.Count * 2 &&
                Volatile.Read(ref publishCount) >= peers.Count, "startup accepts the Unix digest without a record exchange");
            Check(Volatile.Read(ref rounds) == 0, "legacy-format matching pings avoid versions and pull");
            Volatile.Write(ref checkStale, 1);
            var activePeers = peers.Values.Where(peer => peer.Id != pingOnly.Id).ToArray();
            Observe(pingOnly, "/peer/ping", mismatched);
            foreach (var peer in activePeers)
                Observe(peer, "/peer/inference/control", mismatched);
            await Eventually(() => Volatile.Read(ref rounds) >= activePeers.Length, "first live mismatches reconcile promptly");
            Check(Volatile.Read(ref pullFromPingOnly) == 0, "a sync ping never schedules a reverse reconciliation");

            for (var burst = 0; burst < 100; burst++)
                foreach (var peer in activePeers)
                    Observe(peer, "/peer/inference/control", mismatched);
            await Eventually(() => clock.HasTimer(TimeSpan.FromSeconds(10)), "mismatch hints coalesce behind one simulated deadline");
            Check(Volatile.Read(ref rounds) == activePeers.Length, "repeated real requests do not start more sync rounds during the cooldown");
            clock.Advance(TimeSpan.FromSeconds(9));
            Check(Volatile.Read(ref rounds) == activePeers.Length, "no sync round starts before the cooldown expires");
            clock.Advance(TimeSpan.FromSeconds(1));
            await Eventually(() => Volatile.Read(ref rounds) >= activePeers.Length * 2, "the trailing real mismatch is reconciled");
            Check(Volatile.Read(ref rounds) == activePeers.Length * 2 && Volatile.Read(ref pullFromPingOnly) == 0,
                "each real peer gets one trailing round and ping traffic never gets one");
            Console.WriteLine("Mixed digest compatibility and simulated four-peer sync burst checks passed.");
        }
        finally
        {
            await lifetime.CancelAsync();
            await worker;
        }
    }
}
