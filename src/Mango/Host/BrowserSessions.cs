using System.Security.Cryptography;
using Mango.Peers;

namespace Mango.Host;

// Only authenticated tabs exchange the process-only launcher token. Never persist
// the launcher token, a reusable browser secret, or an administration grant.
internal sealed class BrowserSessions(string directory, TimeProvider clock)
{
    internal sealed record Entry(string Digest, DateTimeOffset Expires);
    private readonly string browser = PeerCredentials.Secret();
    private readonly string path = Path.Combine(directory, "browser-sessions.json");
    private readonly SnapshotFile<Entry[]> store = new(Path.Combine(directory, "browser-sessions.json"),
        entries => entries.Length <= 32 && entries.All(entry => entry is not null && PeerCredentials.IsSecret(entry.Digest))
            ? null : "Invalid browser session records.");
    private readonly SemaphoreSlim gate = new(1);
    private bool loaded;

    public async Task<string> IssueAsync()
    {
        await gate.WaitAsync();
        try
        {
            await LoadAsync();
            var now = clock.GetUtcNow();
            var digest = PeerCredentials.Digest(browser);
            if (!store.Value.Any(entry => entry.Digest == digest && entry.Expires > now.AddHours(23)))
                await store.UpdateAsync(entries => [new(digest, now.AddDays(1)),
                    .. entries.Where(entry => entry.Expires > now && entry.Digest != digest).Take(31)]);
            return browser;
        }
        finally { gate.Release(); }
    }

    public async Task<bool> AcceptsAsync(string secret)
    {
        if (!PeerCredentials.IsSecret(secret)) return false;
        // A suspended tab can wake on the same host even after the restart window.
        if (CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(secret), Convert.FromHexString(browser))) return true;
        await gate.WaitAsync();
        try
        {
            if (!loaded && !File.Exists(path) && !File.Exists(path + ".last-good")) return false;
            await LoadAsync();
            var now = clock.GetUtcNow();
            return store.Value.Any(entry => entry.Expires > now && PeerCredentials.Verify(secret, entry.Digest));
        }
        finally { gate.Release(); }
    }

    private async Task LoadAsync()
    {
        if (loaded) return;
        await store.LoadAsync([]);
        loaded = true;
    }
}
