using System.Net;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;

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
    }
}
