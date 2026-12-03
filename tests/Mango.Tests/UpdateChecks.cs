using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;
using Microsoft.Extensions.Hosting;

internal static partial class PeerChecks
{
    internal static async Task TestUpdateAsync(string root)
    {
        using var key = RSA.Create(3072);
        var publisher = key.ExportSubjectPublicKeyInfoPem();
        byte[] zip = [1, 2, 3, 4];
        var manifest = new UpdateManifest("0.0.3", 1, false, "win-x64", zip.Length, Convert.ToHexString(SHA256.HashData(zip)));
        var metadata = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var signature = key.SignData(metadata, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        Check(UpdateFeed.Verify(metadata, signature, publisher, "0.0.3") == manifest, "publisher signature validates the release");
        await CheckManagedUpdateAsync(root, publisher, metadata, signature, zip);
        var linux = manifest with { Platform = "linux-x64" };
        var linuxMetadata = JsonSerializer.SerializeToUtf8Bytes(linux, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var linuxSignature = key.SignData(linuxMetadata, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        Check(UpdateFeed.Verify(linuxMetadata, linuxSignature, publisher, "0.0.3", "linux-x64") == linux,
            "Linux release uses the existing publisher trust root");
        try
        {
            UpdateFeed.Verify(linuxMetadata, linuxSignature, publisher, "0.0.3", "linux-arm64");
            throw new Exception("Signed Linux packages must match the requested architecture.");
        }
        catch (InvalidDataException) { }
        Check(manifest.CanInstall(new MangoRelease("0.0.2", 1)) &&
            !manifest.CanInstall(new MangoRelease("0.0.3", 1)) &&
            !manifest.CanInstall(new MangoRelease("0.0.4", 1)) &&
            !manifest.CanInstall(new MangoRelease("0.0.2", 2)) &&
            !(manifest with { Cutoff = true }).CanInstall(new MangoRelease("0.0.2", 1)),
            "only newer releases in the current protocol window can auto-install");
        try
        {
            UpdateFeed.Verify(metadata, signature, publisher, "0.0.4");
            throw new Exception("Signed metadata must match the GitHub tag.");
        }
        catch (InvalidDataException) { }
        metadata[^2] ^= 1;
        try
        {
            UpdateFeed.Verify(metadata, signature, publisher, "0.0.3");
            throw new Exception("Modified metadata must fail verification.");
        }
        catch (InvalidDataException) { }

        using var http = new HttpClient(new UpdateAssetHandler(zip));
        var feed = new UpdateFeed(http, publisher);
        var download = Path.Combine(root, "update-fixture.zip");
        await feed.DownloadAsync(manifest, download, default);
        Check(File.ReadAllBytes(download).SequenceEqual(zip), "download matches the signed ZIP");
        zip[0] ^= 1;
        try
        {
            await feed.DownloadAsync(manifest, download + ".tampered", default);
            throw new Exception("A modified ZIP must fail verification.");
        }
        catch (InvalidDataException) { }
    }

    private static async Task CheckManagedUpdateAsync(string root, string publisher, byte[] metadata, byte[] signature, byte[] zip)
    {
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(root, "updater-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { MaintenanceDeferred = true });
        Check(!settings.Value.PinVersion && !settings.Value.DailyUpdates, "older settings default to an unpinned version");
        await using var providers = new ProviderCatalog(root);
        await using var peers = new PeerNetwork(root, 0, providers, settings, _ => Task.FromResult(TailnetStatus.Waiting), build: new("0.0.2", 1));
        var installer = new RecordingInstaller(root);
        using var updates = new ManagedUpdates(root, "", settings, peers, false, installer,
            new SignedReleaseHandler(metadata, signature, zip), publisher);
        var newer = new MangoRelease("0.0.3", 1);
        await settings.UpdateAsync(current => current with { PinVersion = true }, default);
        updates.ObservePeerVersion(newer);
        Check((await updates.OfferAsync(new("0.0.3"), default)).State == "Version pinned" && !updates.Status.Contains("queued"),
            "pin blocks both rollout and peer-triggered updates");

        await settings.UpdateAsync(current => current with { PinVersion = false }, default);
        updates.ObservePeerVersion(new("0.0.3", 2));
        updates.ObservePeerVersion(peers.Release);
        Check(!updates.Status.Contains("queued"), "current versions and incompatible advertisements do not trigger updates");
        Check((await updates.OfferAsync(new("0.0.3"), default)).State == "Eligible",
            "fleet rollout eligibility is independent of the daily schedule");
        updates.ObservePeerVersion(newer);
        Check(updates.Status.Contains("0.0.3") && updates.Status.Contains("queued"), "newer compatible observation queues an update");
        using var host = new UpdateLifetime();
        await updates.RunAsync(host).WaitAsync(TimeSpan.FromSeconds(5));
        Check(installer.Applied == "0.0.3" && host.ApplicationStopping.IsCancellationRequested,
            "unpinned peer update verifies the signed release and hands off the drained host for restart");
    }

    private sealed class UpdateLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }

    private sealed class RecordingInstaller(string root) : IUpdateInstall
    {
        public string Platform => "win-x64";
        public string Receipt => Path.Combine(root, "update-result.json");
        public bool Available => true;
        public string? Applied { get; private set; }
        public async Task<string> StageAsync(UpdateFeed feed, UpdateManifest manifest, CancellationToken cancellation)
        {
            var staged = Path.Combine(root, "staged.zip");
            await feed.DownloadAsync(manifest, staged, cancellation);
            return staged;
        }
        public Task ApplyAsync(string stage, string version, CancellationToken cancellation)
        {
            Applied = version;
            return Task.CompletedTask;
        }
        public void Discard(string stage) => File.Delete(stage);
    }

    private sealed class SignedReleaseHandler(byte[] metadata, byte[] signature, byte[] zip) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.Segments[^1] switch
            {
                "mango-update.json" => new ByteArrayContent(metadata),
                "mango-update.sig" => new ByteArrayContent(signature),
                UpdateFeed.Archive => new ByteArrayContent(zip),
                _ => JsonContent.Create(new { tag_name = "v0.0.3", draft = false, prerelease = false, assets = new[]
                {
                    new { name = UpdateFeed.Archive, size = zip.Length },
                    new { name = "mango-update.json", size = metadata.Length },
                    new { name = "mango-update.sig", size = signature.Length }
                } })
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class UpdateAssetHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
