using Mango.Host;

namespace Mango.Peers;

internal sealed partial class PeerNetwork
{
    internal ManagedUpdates? Updates { get; set; }

    internal async Task<bool> PredecessorUpdatedAsync(Guid id, string version, CancellationToken cancellation)
    {
        var current = Snapshot;
        return current.Nodes.TryGetValue(id, out var peer) && !peer.Removed &&
            await SendAsync<object>(current, peer, "ping", null, cancellation) is { Authenticated: true } &&
            peerReleases.GetValueOrDefault(id) is { Compatible: true, Release: { } release } &&
            UpdateManifest.ParseVersion(release.Version) >= UpdateManifest.ParseVersion(version);
    }

    internal async Task<object> ShareUpdateAsync(string version, ManagedUpdates updates, CancellationToken cancellation)
    {
        var current = Snapshot;
        if (current.Self is not null && (!IsMember || !Ready))
            throw new PeerFailure(409, "Wait for Mango to reconnect to its network before updating clients.");

        var members = current.Others.OrderBy(peer => peer.Joined).ThenBy(peer => peer.Id).ToArray();
        var statuses = new string[members.Length];
        async Task RequestAsync(int index, int? delay, Guid? after, CancellationToken token)
        {
            var response = await SendAsync<UpdateReply>(current, members[index], "update",
                new UpdateOffer(version, delay, after), token, timeout: TimeSpan.FromSeconds(18));
            statuses[index] = response?.Body?.State ?? "Unreachable or incompatible";
        }
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellation };
        await Parallel.ForEachAsync(Enumerable.Range(0, members.Length), options, (i, token) => new(RequestAsync(i, null, null, token)));
        Guid? previous = null;
        for (var i = 0; i < members.Length; i++)
        {
            if (statuses[i] != "Eligible")
                continue;
            await RequestAsync(i, 60, previous, cancellation);
            if (statuses[i] == "Queued")
                previous = members[i].Id;
        }
        var local = await updates.OfferAsync(new(version), cancellation);
        if (local.State == "Eligible")
            local = await updates.OfferAsync(new(version, previous is null ? 2 : 60, previous), cancellation);
        return new { Version = version, NeedsOverride = false, Local = local.State,
            Peers = members.Select((peer, i) => new { peer.Name, State = statuses[i] }).ToArray() };
    }
}
