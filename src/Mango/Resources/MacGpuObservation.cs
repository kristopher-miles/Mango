using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Mango.Resources;

// IORegistry driver counters are optional. Missing counters remain unknown; total
// device use is never substituted for external use while Mango owns GPU workers.
internal sealed class MacGpuObservation
{
    internal sealed record Client(string Device, ulong RegistryId, int Process, ulong Nanoseconds);
    internal sealed record Snapshot(DeviceMemory[] Devices, Dictionary<string, double> Totals, Client[] Clients, bool Complete);
    private Dictionary<(string Device, ulong Client, int Pid, long? Start, bool Managed), ulong> previous = [];
    private DateTimeOffset previousAt;
    private bool previousComplete;

    internal (double? External, double? Total) Sample(Snapshot snapshot, Dictionary<int, MacObservation.ProcessStat> processes,
        HashSet<(int Id, long Start)> managed, DateTimeOffset now, bool attributed)
    {
        var current = new Dictionary<(string Device, ulong Client, int Pid, long? Start, bool Managed), ulong>();
        var devices = snapshot.Devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        var identities = new HashSet<(string Device, ulong Client)>();
        var managedPids = managed.Select(worker => worker.Id).ToHashSet();
        var complete = attributed && snapshot.Complete && devices.Count > 0 && devices.Count == snapshot.Devices.Length &&
            managedPids.Count == managed.Count && managed.All(worker => processes.TryGetValue(worker.Id, out var process) &&
                process.Id == worker.Id && process.Start == worker.Start && process.CountersAvailable);
        foreach (var client in snapshot.Clients)
        {
            if (client.Process <= 0 || client.RegistryId == 0 || !devices.Contains(client.Device) ||
                !identities.Add((client.Device, client.RegistryId))) { complete = false; continue; }
            var known = processes.TryGetValue(client.Process, out var process);
            if ((known && process!.Id != client.Process) || (!known && managedPids.Contains(client.Process)))
            { complete = false; continue; }
            // macOS may deny BSD process metadata for system GPU clients. A unique
            // IOKit registry entry identifies that client lifetime independently of
            // PID visibility. Only non-workers may use this external-only fallback.
            // Metadata/ownership transitions remain part of the identity and gap.
            if (!current.TryAdd((client.Device, client.RegistryId, client.Process, known ? process!.Start : null,
                managedPids.Contains(client.Process)), client.Nanoseconds)) complete = false;
        }
        var elapsed = (now - previousAt).TotalSeconds;
        double? external = null;
        if (complete && previousComplete && current.Count > 0 && elapsed > 0 && previousAt != default &&
            previous.Keys.ToHashSet().SetEquals(current.Keys) && current.All(item => item.Value >= previous[item.Key]))
            external = current.Where(item => !item.Key.Managed)
                .GroupBy(item => item.Key.Device)
                .Select(group => Math.Clamp(group.Sum(item => (double)(item.Value - previous[item.Key])) / (elapsed * 1e9) * 100, 0, 100))
                .DefaultIfEmpty(0).Max();
        previous = current;
        previousAt = now;
        previousComplete = complete;
        var total = snapshot.Totals.Count == snapshot.Devices.Length && snapshot.Totals.Count > 0 ? snapshot.Totals.Values.Max() : (double?)null;
        return (external, total);
    }

    internal static Snapshot Read()
    {
        var devices = new List<DeviceMemory>();
        var totals = new Dictionary<string, double>();
        var clients = new List<Client>();
        var complete = true;
        var matching = IOServiceMatching("IOAccelerator");
        if (matching == 0 || IOServiceGetMatchingServices(0, matching, out var services) != 0) return new([], [], [], false);
        try
        {
            uint service;
            while ((service = IOIteratorNext(services)) != 0)
            {
                try
                {
                    if (IORegistryEntryGetRegistryEntryID(service, out var id) != 0) { complete = false; continue; }
                    var device = id.ToString("x", CultureInfo.InvariantCulture);
                    var name = new byte[128];
                    _ = IOObjectGetClass(service, name);
                    var label = Encoding.UTF8.GetString(name).TrimEnd('\0');
                    var integrated = label.Contains("AGX", StringComparison.Ordinal) || label.Contains("Intel", StringComparison.Ordinal) ||
                        label.Contains("Apple", StringComparison.Ordinal);
                    var statistics = Property(service, "PerformanceStatistics");
                    try
                    {
                        if (NumberAt(statistics, "Device Utilization %") is { } utilization && utilization <= 100) totals[device] = utilization;
                        devices.Add(new(device, label, integrated,
                            integrated ? null : LongAt(statistics, "vramTotalBytes"),
                            integrated ? LongAt(statistics, "In use system memory") : LongAt(statistics, "vramUsedBytes")));
                    }
                    finally { Release(statistics); }
                    // kIORegistryIterateRecursively, so nested adapter/Metal clients are included.
                    if (IORegistryEntryCreateIterator(service, "IOService", 1, out var descendants) != 0) { complete = false; continue; }
                    try
                    {
                        uint child;
                        while ((child = IOIteratorNext(descendants)) != 0)
                        {
                            try
                            {
                                if (!IOObjectConformsTo(child, "AGXDeviceUserClient") && !IOObjectConformsTo(child, "IOGPUDeviceUserClient") &&
                                    !IOObjectConformsTo(child, "IOAccelSubmitter2")) continue;
                                var creator = Property(child, "IOUserClientCreator");
                                var usage = Property(child, "AppUsage");
                                try
                                {
                                    var owner = String(creator);
                                    var comma = owner?.IndexOf(',') ?? -1;
                                    if (owner is null || !owner.StartsWith("pid ", StringComparison.Ordinal) || comma < 4 ||
                                        !int.TryParse(owner.AsSpan(4, comma - 4), out var pid) || pid <= 0 || usage == 0 ||
                                        CFGetTypeID(usage) != CFArrayGetTypeID() || IORegistryEntryGetRegistryEntryID(child, out var clientId) != 0)
                                    { complete = false; continue; }
                                    ulong accumulated = 0;
                                    var count = CFArrayGetCount(usage);
                                    if (count is < 0 or > 4096) { complete = false; continue; }
                                    for (nint index = 0; index < count; index++)
                                    {
                                        var row = CFArrayGetValueAtIndex(usage, index);
                                        if (LongAt(row, "accumulatedGPUTime") is not { } time) { complete = false; continue; }
                                        accumulated = checked(accumulated + (ulong)time);
                                    }
                                    clients.Add(new(device, clientId, pid, accumulated));
                                }
                                finally { Release(creator); Release(usage); }
                            }
                            finally { _ = IOObjectRelease(child); }
                        }
                        if (!IOIteratorIsValid(descendants)) complete = false;
                    }
                    finally { _ = IOObjectRelease(descendants); }
                }
                finally { _ = IOObjectRelease(service); }
            }
            if (!IOIteratorIsValid(services)) complete = false;
        }
        finally { _ = IOObjectRelease(services); }
        return new(devices.ToArray(), totals, clients.ToArray(), complete);
    }

    private static nint Property(uint entry, string name)
    {
        var key = CFStringCreateWithCString(0, name, 0x08000100);
        if (key == 0) return 0;
        try { return IORegistryEntryCreateCFProperty(entry, key, 0, 0); }
        finally { CFRelease(key); }
    }

    private static nint At(nint dictionary, string name)
    {
        if (dictionary == 0 || CFGetTypeID(dictionary) != CFDictionaryGetTypeID()) return 0;
        var key = CFStringCreateWithCString(0, name, 0x08000100);
        if (key == 0) return 0;
        try { return CFDictionaryGetValue(dictionary, key); }
        finally { CFRelease(key); }
    }

    private static double? NumberAt(nint dictionary, string name)
    {
        var value = At(dictionary, name);
        return value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetValue(value, 13, out var number) &&
            double.IsFinite(number) && number >= 0 ? number : null;
    }

    private static long? LongAt(nint dictionary, string name)
    {
        var value = At(dictionary, name);
        return value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetInt64(value, 4, out var number) && number >= 0 ? number : null;
    }

    private static string? String(nint value)
    {
        if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID()) return null;
        var buffer = new byte[4096];
        return CFStringGetCString(value, buffer, buffer.Length, 0x08000100) ? Encoding.UTF8.GetString(buffer).TrimEnd('\0') : null;
    }

    private static void Release(nint value) { if (value != 0) CFRelease(value); }
    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(IOKit)] private static extern nint IOServiceMatching(string name);
    [DllImport(IOKit)] private static extern int IOServiceGetMatchingServices(uint port, nint matching, out uint iterator);
    [DllImport(IOKit)] private static extern uint IOIteratorNext(uint iterator);
    [DllImport(IOKit)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool IOIteratorIsValid(uint iterator);
    [DllImport(IOKit)] private static extern int IOObjectRelease(uint value);
    [DllImport(IOKit)] private static extern int IOObjectGetClass(uint value, [Out] byte[] name);
    [DllImport(IOKit)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool IOObjectConformsTo(uint value, string name);
    [DllImport(IOKit)] private static extern int IORegistryEntryGetRegistryEntryID(uint entry, out ulong id);
    [DllImport(IOKit)] private static extern int IORegistryEntryCreateIterator(uint entry, string plane, uint options, out uint iterator);
    [DllImport(IOKit)] private static extern nint IORegistryEntryCreateCFProperty(uint entry, nint key, nint allocator, uint options);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFStringGetCString(nint value, [Out] byte[] buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFDictionaryGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFArrayGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
    [DllImport(CoreFoundation)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(CoreFoundation)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFNumberGetValue(nint value, int type, out double number);
    [DllImport(CoreFoundation, EntryPoint = "CFNumberGetValue")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFNumberGetInt64(nint value, int type, out long number);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
