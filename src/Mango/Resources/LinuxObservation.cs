using System.Globalization;
using System.Net;
using Mango.Providers;

namespace Mango.Resources;

internal sealed class LinuxObservation : IDisposable
{
    private readonly LinuxGpuObservation gpu = new();
    private (long Total, long Busy)? previousCpu;
    private Dictionary<(int Id, long Start), long> previousWorkers = [];

    internal static (ulong Total, ulong Available) ReadRam() =>
        (ReadKiB("/proc/meminfo", "MemTotal"), ReadKiB("/proc/meminfo", "MemAvailable"));

    internal DeviceMemory[]? ReadFreshGpuMemory() => gpu.ReadMemory();

    internal ResourceObservation Sample(CatalogView view, DateTimeOffset now)
    {
        var (total, available) = ReadRam();
        var providers = view.Endpoints.Where(endpoint =>
            (endpoint.Mode == ProviderMode.Managed || view.Models.Any(model => model.EndpointId == endpoint.Id && model.Busy)) &&
            (endpoint.Online || endpoint.OwnedProcessId.HasValue)).ToArray();
        var processes = providers.Length == 0 ? new Dictionary<int, ProcessStat>() : ReadProcesses();
        var listeners = ReadListeners(providers);
        var children = processes.Values.GroupBy(process => process.Parent)
            .ToDictionary(group => group.Key, group => group.Select(process => process.Id).ToList());
        var workers = new Dictionary<Guid, WorkerMemory>();
        var current = new Dictionary<(int Id, long Start), long>();
        var attributed = true;
        foreach (var endpoint in providers)
        {
            var root = endpoint.OwnedProcessId ?? listeners.GetValueOrDefault(endpoint.Id);
            if (!processes.TryGetValue(root, out var owner))
            {
                attributed = false;
                continue;
            }
            var tree = new Dictionary<int, ProcessStat> { [root] = owner };
            WindowsObservation.WalkDescendants(root, children, (parent, child) =>
            {
                var sample = processes[child];
                if (sample.Start < tree[parent].Start) return false;
                tree.Add(child, sample);
                return true;
            });
            foreach (var process in tree.Values)
                current[(process.Id, process.Start)] = process.Cpu;
            var peaks = tree.Keys.Select(id => ReadKiB($"/proc/{id}/status", "VmHWM")).ToArray();
            workers[endpoint.Id] = new(tree.Keys.Order().ToArray(), tree.Values.Sum(process => process.Resident),
                null, peaks.All(bytes => bytes != 0) ? (long)peaks.Sum(bytes => (decimal)bytes) : null);
        }
        if (ReadProcess(Environment.ProcessId) is { } mango)
            current[(mango.Id, mango.Start)] = mango.Cpu;
        else
            attributed = false;

        var stable = WindowsObservation.StableWorkers(previousWorkers.Keys, current.Keys);
        double? totalCpu = null;
        double? managedCpu = null;
        double? externalCpu = null;
        var cpu = ReadCpu();
        if (cpu is { } after && previousCpu is { } before && after.Total > before.Total && after.Busy >= before.Busy)
        {
            var elapsed = after.Total - before.Total;
            totalCpu = Math.Clamp((after.Busy - before.Busy) * 100.0 / elapsed, 0, 100);
            if (attributed && stable)
            {
                var managed = current.Sum(worker => Math.Max(0, worker.Value - previousWorkers[worker.Key]));
                managedCpu = Math.Clamp(managed * 100.0 / elapsed, 0, totalCpu.Value);
                externalCpu = totalCpu - managedCpu;
            }
        }
        previousCpu = cpu;
        previousWorkers = current;
        var graphics = gpu.Sample(now, attributed && stable, current.Keys.Select(key => key.Id).ToHashSet());
        var limitation = !attributed ? "Linux could not identify every local provider worker."
            : !stable || externalCpu is null ? "Linux CPU activity counters are settling or unavailable."
            : graphics.External is null || graphics.Devices?.Any(device => device.TotalBytes is null || device.UsedBytes is null) != false
                ? "Linux GPU activity or memory telemetry is incomplete." : null;
        var hardware = graphics.Devices is { } devices && total > 0
            ? ProviderIdentity.Hash("Linux", string.Join(',', devices.Select(device => $"{device.Id}:{device.Name}:{device.TotalBytes}"))) : null;
        return new(now, (long)total, (long)available, externalCpu, graphics.External, graphics.Devices ?? [], hardware,
            workers, attributed && stable, limitation, managedCpu, totalCpu, graphics.Total);
    }

    private static (long Total, long Busy)? ReadCpu()
    {
        var fields = ReadText("/proc/stat")?.Split('\n', 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields is not { Length: >= 9 } || fields[0] != "cpu") return null;
        var ticks = fields.Skip(1).Take(8).Select(field => long.TryParse(field, out var value) ? value : -1).ToArray();
        return ticks.Any(value => value < 0) ? null : (ticks.Sum(), ticks.Sum() - ticks[3] - ticks[4]);
    }

    private sealed record ProcessStat(int Id, int Parent, long Cpu, long Start, long Resident);

    private static ProcessStat? ReadProcess(int id)
    {
        var stat = ReadText($"/proc/{id}/stat");
        if (stat is null || stat.LastIndexOf(')') is not (> 0 and var end)) return null;
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 22 || fields[0] == "Z" || !int.TryParse(fields[1], out var parent) ||
            !long.TryParse(fields[11], out var user) || !long.TryParse(fields[12], out var kernel) ||
            !long.TryParse(fields[19], out var start) || !long.TryParse(fields[21], out var resident)) return null;
        return new(id, parent, user + kernel, start, Math.Max(0, resident) * Environment.SystemPageSize);
    }

    private static Dictionary<int, ProcessStat> ReadProcesses() => Entries("/proc").Select(entry =>
        int.TryParse(entry.Name, out var id) ? ReadProcess(id) : null).OfType<ProcessStat>().ToDictionary(process => process.Id);

    private static Dictionary<Guid, int> ReadListeners(EndpointStatus[] providers)
    {
        var origins = providers.Where(endpoint => !endpoint.OwnedProcessId.HasValue)
            .Select(endpoint => (endpoint.Id, Uri: new Uri(endpoint.Address))).Where(endpoint => endpoint.Uri.IsLoopback).ToArray();
        if (origins.Length == 0) return [];
        var sockets = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            foreach (var line in (ReadText(table) ?? "").Split('\n'))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || fields[3] != "0A") continue;
                var local = fields[1].Split(':', 2);
                if (local.Length != 2 || !int.TryParse(local[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port) ||
                    !TryAddress(local[0], out var address)) continue;
                foreach (var (id, uri) in origins)
                    if (port == uri.Port && Matches(address, uri) && fields[9] != "0")
                    {
                        var socket = $"socket:[{fields[9]}]";
                        if (!sockets.TryGetValue(socket, out var ids)) sockets[socket] = ids = [];
                        ids.Add(id);
                    }
            }
        if (sockets.Count == 0) return [];

        var owners = new Dictionary<Guid, HashSet<int>>();
        foreach (var entry in Entries("/proc"))
        {
            if (!int.TryParse(entry.Name, out var pid)) continue;
            foreach (var descriptor in Entries($"{entry.FullName}/fd"))
            {
                string? target;
                try { target = descriptor.LinkTarget; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (target is null || !sockets.TryGetValue(target, out var ids)) continue;
                foreach (var id in ids)
                {
                    if (!owners.TryGetValue(id, out var pids)) owners[id] = pids = [];
                    pids.Add(pid);
                }
            }
        }
        return owners.Where(entry => entry.Value.Count == 1).ToDictionary(entry => entry.Key, entry => entry.Value.Single());
    }

    private static bool Matches(IPAddress listener, Uri provider)
    {
        if (listener.IsIPv4MappedToIPv6) listener = listener.MapToIPv4();
        if (listener.Equals(IPAddress.IPv6Any)) return true;
        if (!IPAddress.TryParse(provider.DnsSafeHost, out var host))
            return IPAddress.IsLoopback(listener) || listener.Equals(IPAddress.Any);
        if (host.IsIPv4MappedToIPv6) host = host.MapToIPv4();
        return listener.Equals(host) || listener.Equals(IPAddress.Any) && host.AddressFamily == listener.AddressFamily;
    }

    private static bool TryAddress(string hex, out IPAddress address)
    {
        address = IPAddress.None;
        if (hex.Length is not (8 or 32)) return false;
        Span<byte> bytes = stackalloc byte[hex.Length / 2];
        for (var offset = 0; offset < hex.Length; offset += 8)
        {
            if (!uint.TryParse(hex.AsSpan(offset, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var word)) return false;
            BitConverter.TryWriteBytes(bytes[(offset / 2)..], word);
        }
        address = new IPAddress(bytes);
        return true;
    }

    private static ulong ReadKiB(string path, string key)
    {
        var line = ReadText(path)?.Split('\n').FirstOrDefault(value => value.StartsWith(key + ':', StringComparison.Ordinal));
        var fields = line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return fields is { Length: 3 } && fields[2] == "kB" && ulong.TryParse(fields[1], out var value) ? value * 1024 : 0;
    }

    internal static string? ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static FileSystemInfo[] Entries(string path)
    {
        try { return new DirectoryInfo(path).GetFileSystemInfos(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    public void Dispose() => gpu.Dispose();
}
