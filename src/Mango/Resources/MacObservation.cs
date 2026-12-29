using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Mango.Providers;

namespace Mango.Resources;

// Darwin's public Mach/libproc interfaces supply CPU, memory and process identities.
// Listener ownership is resolved by the system lsof utility, without reading arguments.
internal sealed class MacObservation : IDisposable
{
    internal sealed record ProcessStat(int Id, int Parent, long Start, ulong CpuNanoseconds, long Resident, bool CountersAvailable = true);
    internal sealed record Listener(int Process, IPAddress Address, int Port);
    internal sealed record Snapshot(ulong TotalRam, ulong FreeRam, uint[]? Cpu, int CpuCount,
        Dictionary<int, ProcessStat> Processes, Listener[] Listeners, MacGpuObservation.Snapshot Graphics);
    private readonly Func<CatalogView, Snapshot> read;
    private readonly MacGpuObservation gpu = new();
    private Snapshot? previous;
    private DateTimeOffset previousAt;
    private Dictionary<(int Id, long Start), ulong> previousWorkers = [];

    public MacObservation(Func<CatalogView, Snapshot>? read = null) => this.read = read ?? Read;

    internal DeviceMemory[] ReadFreshGpuMemory() => MacGpuObservation.Read().Devices;

    private Snapshot Read(CatalogView view)
    {
        var memory = ReadRam();
        return new(memory.Total, memory.Available, ReadCpu(), Environment.ProcessorCount,
            ReadProcesses(), ReadListeners(view), MacGpuObservation.Read());
    }

    internal ResourceObservation Sample(CatalogView view, DateTimeOffset now)
    {
        var snapshot = read(view);
        var providers = view.Endpoints.Where(endpoint =>
            (endpoint.Mode == ProviderMode.Managed || view.Models.Any(model => model.EndpointId == endpoint.Id && model.Busy)) &&
            (endpoint.Online || endpoint.OwnedProcessId.HasValue)).ToArray();
        var children = snapshot.Processes.Values.GroupBy(process => process.Parent)
            .ToDictionary(group => group.Key, group => group.Select(process => process.Id).ToList());
        var workers = new Dictionary<Guid, WorkerMemory>();
        var current = new Dictionary<(int Id, long Start), ulong>();
        var attributed = true;
        foreach (var endpoint in providers)
        {
            var matches = endpoint.OwnedProcessId is { } owned ? [owned] :
                ListenerOwners(new Uri(endpoint.Address), snapshot.Listeners);
            if (matches.Length != 1 || !snapshot.Processes.TryGetValue(matches[0], out var owner))
            {
                attributed = false;
                continue;
            }
            var tree = new Dictionary<int, ProcessStat> { [owner.Id] = owner };
            WindowsObservation.WalkDescendants(owner.Id, children, (parent, child) =>
            {
                var process = snapshot.Processes[child];
                if (process.Start < tree[parent].Start) return false;
                tree[child] = process;
                return true;
            });
            foreach (var process in tree.Values)
            {
                attributed &= process.CountersAvailable;
                current[(process.Id, process.Start)] = process.CpuNanoseconds;
            }
            workers[endpoint.Id] = new(tree.Keys.Order().ToArray(), tree.Values.Sum(process => process.Resident), null, null);
        }
        if (snapshot.Processes.TryGetValue(Environment.ProcessId, out var mango) && mango.CountersAvailable)
            current[(mango.Id, mango.Start)] = mango.CpuNanoseconds;
        else attributed = false;
        var stable = WindowsObservation.StableWorkers(previousWorkers.Keys, current.Keys) &&
            current.All(item => previousWorkers.TryGetValue(item.Key, out var before) && item.Value >= before);
        double? totalCpu = CpuPercent(previous?.Cpu, snapshot.Cpu);
        double? managedCpu = null;
        double? externalCpu = null;
        var elapsed = (now - previousAt).TotalSeconds;
        if (attributed && stable && totalCpu is not null && elapsed > 0 && snapshot.CpuCount > 0)
        {
            managedCpu = Math.Clamp(current.Sum(item => (double)(item.Value - previousWorkers[item.Key])) /
                (elapsed * 1e9 * snapshot.CpuCount) * 100, 0, totalCpu.Value);
            externalCpu = Math.Max(0, totalCpu.Value - managedCpu.Value);
        }
        var graphics = gpu.Sample(snapshot.Graphics, snapshot.Processes, current.Keys.ToHashSet(), now, attributed && stable);
        previous = snapshot;
        previousAt = now;
        previousWorkers = current;
        var limitation = !attributed ? "macOS could not identify every local provider worker."
            : externalCpu is null ? "macOS provider CPU activity counters are settling or unavailable."
            : graphics.External is null ? "macOS GPU activity attribution is settling or unavailable on this driver." : null;
        return new(now, (long)snapshot.TotalRam, (long)snapshot.FreeRam, externalCpu, graphics.External,
            snapshot.Graphics.Devices, snapshot.TotalRam > 0 && snapshot.Graphics.Devices.Length > 0
                ? ProviderIdentity.Hash("macOS", string.Join(',', snapshot.Graphics.Devices.Select(device => $"{device.Id}:{device.Name}:{device.TotalBytes}"))) : null,
            workers, attributed && stable, limitation, managedCpu, totalCpu, graphics.Total);
    }

    internal static double? CpuPercent(uint[]? before, uint[]? after)
    {
        if (before is not { Length: 4 } || after is not { Length: 4 }) return null;
        var delta = after.Select((value, index) => (ulong)unchecked(value - before[index])).ToArray();
        var total = delta.Sum(value => (double)value);
        // CPU_STATE_USER, SYSTEM, IDLE, NICE. uint subtraction handles counter rollover.
        return total > 0 ? Math.Clamp((total - delta[2]) / total * 100, 0, 100) : null;
    }

    internal static int[] ListenerOwners(Uri origin, IEnumerable<Listener> listeners)
    {
        if (!origin.IsLoopback) return [];
        var host = IPAddress.TryParse(origin.DnsSafeHost.Trim('[', ']'), out var ip) ? ip : null;
        return listeners.Where(listener => listener.Port == origin.Port &&
            (host is null ? IPAddress.IsLoopback(listener.Address) || listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any)
                : listener.Address.Equals(host) || listener.Address.Equals(IPAddress.IPv6Any) ||
                    listener.Address.Equals(IPAddress.Any) && host.AddressFamily == listener.Address.AddressFamily))
            .Select(listener => listener.Process).Distinct().ToArray();
    }

    internal static Listener[] ParseListeners(string text)
    {
        var listeners = new List<Listener>();
        var pid = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('p')) { _ = int.TryParse(line.AsSpan(1), out pid); continue; }
            if (pid <= 0 || !line.StartsWith('n')) continue;
            var address = line[1..].Replace(" (LISTEN)", "", StringComparison.Ordinal);
            var split = address.LastIndexOf(':');
            if (split < 1 || !int.TryParse(address.AsSpan(split + 1), out var port)) continue;
            var host = address[..split].Trim('[', ']');
            if (host == "*")
            {
                listeners.Add(new(pid, IPAddress.Any, port));
                listeners.Add(new(pid, IPAddress.IPv6Any, port));
            }
            else if (IPAddress.TryParse(host, out var ip)) listeners.Add(new(pid, ip, port));
        }
        return listeners.ToArray();
    }

    private static Listener[] ReadListeners(CatalogView view)
    {
        var ports = view.Endpoints.Where(endpoint => !endpoint.OwnedProcessId.HasValue &&
            (endpoint.Mode == ProviderMode.Managed || view.Models.Any(model => model.EndpointId == endpoint.Id && model.Busy)))
            .Select(endpoint => new Uri(endpoint.Address)).Where(uri => uri.IsLoopback).Select(uri => uri.Port).Distinct().ToArray();
        if (ports.Length == 0) return [];
        try
        {
            var start = new ProcessStartInfo("/usr/sbin/lsof")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-nP", "-a", "-sTCP:LISTEN", "-Fpn" }) start.ArgumentList.Add(argument);
            start.ArgumentList.Add("-iTCP:" + string.Join(',', ports));
            using var process = Process.Start(start)!;
            var output = ReadBoundedAsync(process.StandardOutput);
            var errors = ReadBoundedAsync(process.StandardError);
            if (!process.WaitForExit(2000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return [];
            }
            var text = output.GetAwaiter().GetResult();
            _ = errors.GetAwaiter().GetResult();
            return process.ExitCode == 0 && text is not null ? ParseListeners(text) : [];
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException) { return []; }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader)
    {
        var result = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            if (result.Length + count > 512 * 1024) overflow = true;
            if (!overflow) result.Append(buffer, 0, count);
        }
        return overflow ? null : result.ToString();
    }

    // The host send right is process-lifetime state, not one leaked right per sample.
    private static readonly Lazy<uint> Host = new(mach_host_self);
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
    private const string ProcLibrary = "/usr/lib/libproc.dylib";

    internal static (ulong Total, ulong Available) ReadRam()
    {
        nuint bytes = 8;
        if (sysctlbyname("hw.memsize", out var total, ref bytes, 0, 0) != 0 || bytes != 8) return (0, 0);
        var vm = new uint[64];
        uint count = (uint)vm.Length;
        // HOST_VM_INFO64 starts with free, active, inactive, wired page counts.
        if (host_statistics64(Host.Value, 4, vm, ref count) != 0 || count < 4) return (total, 0);
        return (total, Math.Min(total, ((ulong)vm[0] + vm[2]) * (ulong)Environment.SystemPageSize));
    }

    private static uint[]? ReadCpu()
    {
        var cpu = new uint[4];
        uint count = 4;
        return host_statistics(Host.Value, 3, cpu, ref count) == 0 && count == 4 ? cpu : null;
    }

    private static Dictionary<int, ProcessStat> ReadProcesses()
    {
        var ids = new int[65536];
        var count = proc_listallpids(ids, ids.Length * sizeof(int));
        var result = new Dictionary<int, ProcessStat>();
        if (count <= 0 || count >= ids.Length) return result;
        var bsd = new byte[136];
        var verified = new byte[136];
        var task = new byte[96];
        foreach (var pid in ids.Take(count).Where(pid => pid > 0))
        {
            // PROC_PIDTBSDINFO and PROC_PIDTASKINFO, from sys/proc_info.h.
            if (proc_pidinfo(pid, 3, 0, bsd, bsd.Length) != bsd.Length || BitConverter.ToUInt32(bsd, 4) == 5) continue;
            var start = checked((long)(BitConverter.ToUInt64(bsd, 120) * 1_000_000 + BitConverter.ToUInt64(bsd, 128)));
            var available = proc_pidinfo(pid, 4, 0, task, task.Length) == task.Length;
            available &= proc_pidinfo(pid, 3, 0, verified, verified.Length) == verified.Length &&
                BitConverter.ToUInt64(bsd, 120) == BitConverter.ToUInt64(verified, 120) &&
                BitConverter.ToUInt64(bsd, 128) == BitConverter.ToUInt64(verified, 128);
            result[pid] = new(pid, BitConverter.ToInt32(bsd, 16), start,
                available ? BitConverter.ToUInt64(task, 16) + BitConverter.ToUInt64(task, 24) : 0,
                available ? (long)BitConverter.ToUInt64(task, 8) : 0, available);
        }
        return result;
    }

    [DllImport(SystemLibrary)] private static extern uint mach_host_self();
    [DllImport(SystemLibrary)] private static extern int host_statistics(uint host, int flavor, [Out] uint[] info, ref uint count);
    [DllImport(SystemLibrary)] private static extern int host_statistics64(uint host, int flavor, [Out] uint[] info, ref uint count);
    [DllImport(SystemLibrary)] private static extern int sysctlbyname(string name, out ulong value, ref nuint size, nint input, nuint inputSize);
    [DllImport(ProcLibrary)] private static extern int proc_listallpids([Out] int[] buffer, int bytes);
    [DllImport(ProcLibrary)] private static extern int proc_pidinfo(int pid, int flavor, ulong arg, [Out] byte[] buffer, int bytes);
    public void Dispose() { }
}
