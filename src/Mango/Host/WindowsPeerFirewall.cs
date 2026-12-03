using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Mango.Peers;

namespace Mango.Host;

internal static class WindowsPeerFirewall
{
    internal const string Argument = "--repair-windows-firewall";
    private const int Tcp = 6;
    private const int Inbound = 1;
    private const int Block = 0;
    private const int Allow = 1;
    private const int AllProfiles = int.MaxValue;
    private const string Any = "*";
    private const string AllPorts = "*";
    private static readonly string TailnetAddresses = $"{Tailnet.Ipv4},{Tailnet.Ipv6}";
    private static readonly string OutsideAddresses = string.Join(',', Outside(Tailnet.Ipv4).Concat(Outside(Tailnet.Ipv6)));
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
            var otherAdapters = adapters.Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                !tailnet.Contains(adapter.Name, StringComparer.OrdinalIgnoreCase)).Select(adapter => adapter.Name).ToArray();
            var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(endpoint => observed.LocalAddresses.Contains(endpoint.Address)).Select(endpoint => endpoint.Port).ToHashSet();
            return Apply(Environment.ProcessPath!, port, tailnet, otherAdapters, listening);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NetworkInformationException or
            UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Console.Error.WriteLine(error.Message);
            return error.HResult == 0 ? 1 : error.HResult;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int Apply(string executable, int port, string[] tailnet, string[] otherAdapters, HashSet<int> listening)
    {
        var group = "Mango Tailscale " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable.ToUpperInvariant())))[..16];
        using var mutex = new Mutex(false, $@"Global\{group}");
        try
        {
            if (!mutex.WaitOne(0))
                return 4;
        }
        catch (AbandonedMutexException) { }
        try { return Configure(executable, port, tailnet, otherAdapters, listening, group); }
        finally { mutex.ReleaseMutex(); }
    }

    [SupportedOSPlatform("windows")]
    private static int Configure(string executable, int port, string[] tailnet, string[] otherAdapters, HashSet<int> listening,
        string group)
    {
        dynamic policy = Create("HNetCfg.FwPolicy2");
        if ((int)policy.LocalPolicyModifyState != 0)
            return 3;
        dynamic rules = policy.Rules;
        var previous = new List<object>();
        var broadDenies = new List<object>();
        var ports = new SortedSet<int> { port };
        var profiles = 0;
        foreach (dynamic rule in (IEnumerable)rules)
        {
            if (!string.Equals(Environment.ExpandEnvironmentVariables((string?)rule.ApplicationName ?? ""), executable,
                    StringComparison.OrdinalIgnoreCase) || (int)rule.Protocol != Tcp || (int)rule.Direction != Inbound)
                continue;
            if ((string?)rule.Grouping == group)
            {
                previous.Add(rule);
                if ((int)rule.Action == Block)
                    profiles |= (int)rule.Profiles;
                else if ((bool)rule.Enabled && int.TryParse((string?)rule.LocalPorts, out var priorPort) && listening.Contains(priorPort))
                    ports.Add(priorPort);
            }
            else if ((bool)rule.Enabled && (int)rule.Action == Block && IsBroad(rule))
            {
                broadDenies.Add(rule);
                profiles |= (int)rule.Profiles;
            }
        }

        var generation = $"{group} {Guid.NewGuid():N}";
        var names = new List<string>();
        var narrowed = new List<object>();
        var disabled = new List<object>();
        var firstPermit = int.MaxValue;
        try
        {
            if (profiles != 0)
            {
                if (otherAdapters.Length != 0)
                    Stage("other adapters", Block, profiles, Any, TailnetAddresses, AllPorts, otherAdapters);
                Stage("other addresses", Block, profiles, OutsideAddresses, TailnetAddresses, AllPorts, []);
                Stage("other ports", Block, profiles, TailnetAddresses, TailnetAddresses, OutsidePorts(ports), []);
            }
            firstPermit = names.Count;
            foreach (var allowedPort in ports)
                Stage($"peer listener {allowedPort}", Allow, AllProfiles, TailnetAddresses, TailnetAddresses,
                    allowedPort.ToString(CultureInfo.InvariantCulture), tailnet);

            // Disabled candidates are validated by Windows before any existing block is narrowed.
            foreach (var guard in names.Take(firstPermit))
                rules.Item(guard).Enabled = true;
            foreach (dynamic rule in broadDenies)
            {
                rule.RemoteAddresses = OutsideAddresses;
                narrowed.Add(rule);
            }
            foreach (var permit in names.Skip(firstPermit))
                rules.Item(permit).Enabled = true;
            foreach (dynamic rule in previous)
            {
                if ((bool)rule.Enabled)
                {
                    rule.Enabled = false;
                    disabled.Add(rule);
                }
            }
        }
        catch
        {
            var restored = true;
            foreach (dynamic rule in narrowed)
                try { rule.RemoteAddresses = Any; }
                catch (COMException error) { restored = false; Console.Error.WriteLine(error.Message); }
            foreach (dynamic rule in disabled)
                try { rule.Enabled = true; }
                catch (COMException error) { restored = false; Console.Error.WriteLine(error.Message); }
            if (restored)
                foreach (var name in names)
                    TryRemove(name);
            else
                foreach (var permit in names.Skip(firstPermit))
                    TryRemove(permit);
            throw;
        }

        foreach (dynamic rule in previous)
            TryRemove((string)rule.Name);
        return 0;

        void Stage(string label, int action, int ruleProfiles, string addresses, string sources, string ports, string[] interfaces)
        {
            dynamic rule = Create("HNetCfg.FWRule");
            var name = $"{generation} {label}";
            rule.Name = name;
            rule.Grouping = group;
            rule.ApplicationName = executable;
            rule.Protocol = Tcp;
            rule.Direction = Inbound;
            rule.Profiles = ruleProfiles;
            rule.Action = action;
            if (addresses != Any)
                rule.LocalAddresses = addresses;
            if (sources != Any)
                rule.RemoteAddresses = sources;
            if (ports != AllPorts)
                rule.LocalPorts = ports;
            if (interfaces.Length != 0)
                rule.Interfaces = interfaces.Cast<object>().ToArray();
            rule.Enabled = false;
            rules.Add(rule);
            names.Add(name);
            if (interfaces.Length != 0 &&
                (rules.Item(name).Interfaces is not Array applied ||
                 !interfaces.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(applied.OfType<string>())))
                throw new InvalidOperationException("Windows did not retain Mango's firewall interface scope.");
        }

        void TryRemove(string name)
        {
            try { rules.Remove(name); }
            catch (COMException error) { Console.Error.WriteLine(error.Message); }
        }
    }

    private static bool IsBroad(dynamic rule)
    {
        return IsAny((string?)rule.LocalAddresses) && IsAny((string?)rule.RemoteAddresses) &&
            IsAny((string?)rule.LocalPorts) && IsAny((string?)rule.RemotePorts) &&
            rule.Interfaces is not Array { Length: > 0 } &&
            ((string?)rule.InterfaceTypes is null or "" or "*" or "All") && string.IsNullOrEmpty((string?)rule.ServiceName);
    }

    private static bool IsAny(string? value) => value is null or "" or "*" or "Any";

    [SupportedOSPlatform("windows")]
    private static object Create(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)
        ?? throw new InvalidOperationException("Windows Firewall is unavailable.");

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

    internal static string OutsidePorts(SortedSet<int> allowed)
    {
        var ranges = new List<string>();
        var first = 1;
        foreach (var port in allowed.Append(65536))
        {
            if (first < port)
                ranges.Add(first == port - 1 ? first.ToString(CultureInfo.InvariantCulture) : $"{first}-{port - 1}");
            first = port + 1;
        }
        return string.Join(',', ranges);
    }
}
