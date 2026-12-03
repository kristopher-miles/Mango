using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Mango.Peers;

internal sealed record TailnetStatus(string? Device, IPAddress[] LocalAddresses, TailnetCandidate[] Candidates, string Message,
    IPAddress[]? InterfaceAddressesOnReadFailure = null)
{
    public static readonly TailnetStatus Waiting = new(null, [], [], "Checking Tailscale.");
}

internal sealed record TailnetCandidate(string Device, IPAddress[] Addresses);

internal static class Tailnet
{
    internal static readonly IPNetwork Ipv4 = IPNetwork.Parse("100.64.0.0/10");
    internal static readonly IPNetwork Ipv6 = IPNetwork.Parse("fd7a:115c:a1e0::/48");

    public static bool Contains(IPAddress? address)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetwork ? Ipv4.Contains(address) : Ipv6.Contains(address);
    }

    public static Uri? Address(string? input, int defaultPort = PeerLimits.DefaultPort)
    {
        if (input is not { Length: > 0 and <= 128 })
            return null;
        var value = input.Trim();
        if ((!value.StartsWith('[') || value.EndsWith(']')) &&
            IPAddress.TryParse(value, out var address) && Contains(address))
            return new UriBuilder("http", address.ToString(), defaultPort).Uri;
        if (!value.Contains("://", StringComparison.Ordinal))
            value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !IPAddress.TryParse(uri.DnsSafeHost, out address) || !Contains(address))
            return null;
        return new UriBuilder("http", address.ToString(), uri.IsDefaultPort && !ExplicitPort(value) ? defaultPort : uri.Port).Uri;
    }

    private static bool ExplicitPort(string value)
    {
        var host = value[7..].TrimEnd('/');
        return host.StartsWith('[') ? host.Contains("]:", StringComparison.Ordinal) : host.Contains(':');
    }

    public static string Origin(IPAddress address, int port) =>
        new UriBuilder("http", address.ToString(), port).Uri.GetLeftPart(UriPartial.Authority);

    public static async Task<TailnetStatus> ReadAsync(CancellationToken stopping)
    {
        var windows = OperatingSystem.IsWindows();
        var mac = OperatingSystem.IsMacOS();
        const string macApp = "/Applications/Tailscale.app/Contents/MacOS/Tailscale";
        var executable = windows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe")
            : mac && File.Exists(macApp) ? macApp : "tailscale";
        if (windows && !File.Exists(executable))
            return new(null, [], [], "Tailscale is missing. Install and sign in to the Windows Tailscale client.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (mac)
                start.Environment["TAILSCALE_BE_CLI"] = "1";
            start.ArgumentList.Add("status");
            start.ArgumentList.Add("--json");
            using var process = Process.Start(start);
            if (process is null)
                return ReadFailure("Tailscale status could not start.");
            string json;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                json = await output;
                await error;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill();
                throw;
            }
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var state = String(root, "BackendState");
            if (state is null)
                return ReadFailure("Tailscale status did not report a backend state.");
            if (state != "Running")
                return new(null, [], [], "Tailscale is disconnected. Sign in or reconnect before enrolling.");
            if (!root.TryGetProperty("Self", out var self) || String(self, "ID") is not { Length: > 0 } device)
                return ReadFailure("Tailscale did not report this device's identity.");
            var bound = InterfaceAddresses();
            var local = Addresses(root).Where(bound.Contains).ToArray();
            var candidates = root.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object
                ? peers.EnumerateObject().Select(peer => new TailnetCandidate(String(peer.Value, "ID") ?? "",
                    Addresses(peer.Value))).Where(peer => peer.Addresses.Length > 0)
                    .Take(PeerLimits.DiscoveryCandidates).ToArray() : [];
            return new(device, local, candidates, local.Length > 0
                ? "Tailscale is connected." : "Tailscale has no active local interface address.");
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return ReadFailure("Tailscale status timed out.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or JsonException or NetworkInformationException)
        {
            return ReadFailure("Tailscale status is unavailable. Check the client and this user's permissions.");
        }
    }

    private static IPAddress[] InterfaceAddresses()
    {
        var windows = OperatingSystem.IsWindows();
        var mac = OperatingSystem.IsMacOS();
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => windows
                ? IsWindowsAdapter(item)
                : (mac ? item.Name.StartsWith("utun", StringComparison.Ordinal) : item.Name == "tailscale0") &&
                    item.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses.Select(entry => entry.Address))
            .ToArray();
    }

    internal static bool IsWindowsAdapter(NetworkInterface adapter) =>
        adapter.OperationalStatus == OperationalStatus.Up &&
        (adapter.Name.Equals("Tailscale", StringComparison.OrdinalIgnoreCase) ||
         adapter.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase));

    private static TailnetStatus ReadFailure(string message)
    {
        IPAddress[] addresses;
        try { addresses = InterfaceAddresses(); }
        catch (NetworkInformationException) { addresses = []; }
        return new(null, [], [], message, addresses);
    }

    private static string? String(JsonElement entry, string property) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IPAddress[] Addresses(JsonElement entry) =>
        entry.TryGetProperty("TailscaleIPs", out var addresses) && addresses.ValueKind == JsonValueKind.Array
            ? addresses.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => IPAddress.TryParse(value.GetString(), out var address) ? address : null)
                .OfType<IPAddress>().Where(Contains).OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .Distinct().ToArray()
            : [];
}
