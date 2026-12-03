using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mango.Peers;

namespace Mango.Host;

internal static class WindowsPeerFirewall
{
    internal const string Argument = "--repair-windows-firewall";
    private static int repairing;

    internal static bool Available => OperatingSystem.IsWindows() && Environment.ProcessPath is { } path &&
        string.Equals(Path.GetFileName(path), "Mango.exe", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Mango.package"));

    internal static async Task<object> RequestAsync(int port)
    {
        if (!Available)
            throw new PeerFailure(409, "Firewall repair requires the extracted Windows Mango package.");
        if (Interlocked.Exchange(ref repairing, 1) != 0)
            throw new PeerFailure(409, "A Windows Firewall repair is already running.");
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add(Argument);
            start.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
            using var process = Process.Start(start) ?? throw new PeerFailure(500, "Windows could not start the Mango firewall repair.");
            await process.WaitForExitAsync();
            return process.ExitCode switch
            {
                0 => new { Message = "Mango's Tailscale TCP firewall rules are ready." },
                2 => throw new PeerFailure(409, "Connect Tailscale on this computer before repairing the firewall."),
                3 => throw new PeerFailure(409, "Windows policy prevents local firewall rules from taking effect."),
                4 => throw new PeerFailure(409, "A Windows Firewall repair for this installation is already running."),
                20 => throw new PeerFailure(500, "Windows could not inspect Mango's firewall rules."),
                21 => throw new PeerFailure(500, "Windows could not validate Mango's Tailscale firewall rules."),
                22 => throw new PeerFailure(500, "Windows could not activate Mango's firewall rules. The repair attempted to restore the previous rules."),
                _ => throw new PeerFailure(500, $"Windows could not apply Mango's Tailscale firewall rules (0x{process.ExitCode:X8}).")
            };
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { throw new PeerFailure(409, "Windows administrator approval was canceled."); }
        catch (Win32Exception)
        { throw new PeerFailure(500, "Windows could not start the Mango firewall repair."); }
        finally { Volatile.Write(ref repairing, 0); }
    }

    [SupportedOSPlatform("windows")]
    internal static int Run(int port)
    {
        if (!Available || port is < 1 or > 65535)
            return 1;
        try
        {
            var observed = Tailnet.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            var tailnet = adapters.Where(Tailnet.IsWindowsAdapter).Where(adapter => adapter.GetIPProperties().UnicastAddresses
                .Any(address => observed.LocalAddresses.Contains(address.Address))).Select(adapter => adapter.Name).ToArray();
            if (tailnet.Length == 0)
                return 2;
            return Apply(Environment.ProcessPath!, port, tailnet, observed.LocalAddresses);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or NetworkInformationException or
            UnauthorizedAccessException or Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return error.HResult == 0 ? 1 : error.HResult;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int Apply(string executable, int port, string[] tailnet, IPAddress[] local)
    {
        var group = "Mango Tailscale " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable.ToUpperInvariant())))[..16];
        using var mutex = new Mutex(false, $@"Global\{group}");
        try
        {
            if (!mutex.WaitOne(0))
                return 4;
        }
        catch (AbandonedMutexException) { }
        try { return Configure(executable, port, tailnet, local, group); }
        finally { mutex.ReleaseMutex(); }
    }

    private static int Configure(string executable, int port, string[] tailnet, IPAddress[] local, string group)
    {
        using var command = new StreamReader(typeof(WindowsPeerFirewall).Assembly.GetManifestResourceStream("Mango.ConfigurePeerFirewall")!);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command.ReadToEnd())) })
            start.ArgumentList.Add(argument);
        start.Environment["MANGO_FIREWALL_SCOPE"] = JsonSerializer.Serialize(new
        {
            executable, port, tailnet, group, local = local.Select(address => address.ToString()),
            addresses = new[] { Tailnet.Ipv4.ToString(), Tailnet.Ipv6.ToString() },
            outside = Outside(Tailnet.Ipv4).Concat(Outside(Tailnet.Ipv6)).Select(network => network.ToString())
        });
        using var process = Process.Start(start) ?? throw new IOException("Windows could not start NetSecurity.");
        process.WaitForExit();
        return process.ExitCode;
    }

    internal static IEnumerable<IPNetwork> Outside(IPNetwork network)
    {
        var address = network.BaseAddress.GetAddressBytes();
        var prefix = new byte[address.Length];
        for (var bit = 0; bit < network.PrefixLength; bit++)
        {
            var index = bit / 8;
            var mask = (byte)(128 >> (bit % 8));
            var alternative = (byte[])prefix.Clone();
            if ((address[index] & mask) == 0)
                alternative[index] |= mask;
            else
                prefix[index] |= mask;
            yield return new(new IPAddress(alternative), bit + 1);
        }
    }

}
