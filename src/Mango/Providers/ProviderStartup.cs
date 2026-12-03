using System.Collections.Concurrent;

namespace Mango.Providers;

internal sealed partial class ProviderCatalog
{
    private readonly ConcurrentDictionary<Guid, string[]> startupWork = new();
    private const string StartupWorkWait = "Waiting for the provider to confirm that work from before Mango started has settled.";

    internal string[] StartupEvidence => startupWork.Values.SelectMany(work => work).ToArray();

    internal async Task InspectStartupAsync(CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        try
        {
            foreach (var endpoint in store.Value.Endpoints)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(endpoint.Profile == ProviderProfile.Strata ? StrataAdapter.ReleaseTimeout : ProviderLimits.ControlTimeout);
                try { await RefreshOneAsync(endpoint.Id, timeout.Token, startupScan: true); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { Publish(); }
            }
        }
        finally { ReleaseOperation(); }
    }

    private async Task CheckStartupInventoryAsync(Guid id, ProviderAdapter adapter, ProviderInventory inventory,
        bool startupScan, CancellationToken cancellation)
    {
        var prior = startupWork.GetValueOrDefault(id) ?? [];
        var evidence = new List<string>();
        foreach (var model in inventory.Models)
        {
            var previouslyBusy = prior.Contains(model.Id);
            if (model.Instances.Length == 0)
            {
                if (previouslyBusy && model.AmbiguousInstance)
                    evidence.Add(model.Id);
                continue;
            }
            if (!startupScan && !previouslyBusy) continue;
            var idle = await InspectIdleAsync(adapter, model, cancellation);
            if (idle == false || previouslyBusy && idle is null)
                evidence.Add(model.Id);
        }
        if (evidence.Count == 0)
            startupWork.TryRemove(id, out _);
        else
            startupWork[id] = evidence.ToArray();
    }

    private static async Task<bool?> InspectIdleAsync(ProviderAdapter adapter, ProviderModel model, CancellationToken cancellation)
    {
        if (model.Instances.Any(instance => instance.Busy)) return false;
        if (cancellation.IsCancellationRequested) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await adapter.CheckIdleAsync(model, timeout.Token); }
        catch (Exception error) when (error is ProviderFailure or IOException or OperationCanceledException) { return null; }
    }

    internal void RefreshObservedStartupWork()
    {
        foreach (var id in startupWork.Keys)
            SignalRefresh(id);
    }

    private Guid? StartupBlocker(Deployment target, CatalogView snapshot, bool load)
    {
        foreach (var (endpoint, work) in startupWork)
        {
            if (endpoint != target.EndpointId && !load)
                continue;
            foreach (var deployment in work)
            {
                var model = snapshot.Models.FirstOrDefault(model => model.Id == deployment && model.EndpointId == endpoint);
                if (endpoint != target.EndpointId && model?.Model.Origin == ModelOrigin.LmLink)
                    continue;
                // Independently observed YOLO execution does not reserve its siblings.
                if (deployment == target.Id || model is null || !target.Yolo || !model.Yolo)
                    return endpoint;
            }
        }
        return null;
    }

    private void CheckStartupWork(Deployment target, CatalogView snapshot, bool load)
    {
        if (StartupBlocker(target, snapshot, load) is not { } endpoint)
            return;
        SignalRefresh(endpoint);
        throw new ProviderFailure(503, StartupWorkWait, capacityWait: true);
    }
}
