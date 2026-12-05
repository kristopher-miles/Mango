using System.Runtime.InteropServices;

namespace Mango.Resources;

internal sealed class LinuxGpuObservation : IDisposable
{
    private const string Pci = "/sys/bus/pci/devices";
    private const string Nvml = "libnvidia-ml.so.1";
    private const int InsufficientSize = 7;
    private const int NotFound = 6;
    private bool triedNvml;
    private bool nvidiaAvailable;
    private ulong lastSample;

    private sealed record Gpu(string Path, DeviceMemory Memory, nint NvidiaHandle);

    internal DeviceMemory[]? ReadMemory() => ReadDevices()?.Select(device => device.Memory).ToArray();

    internal (DeviceMemory[]? Devices, double? Total, double? External) Sample(DateTimeOffset now,
        bool attributed, HashSet<int> workers)
    {
        var devices = ReadDevices();
        if (devices is null) return (null, null, null);
        var total = new List<double?>();
        var external = new List<double?>();
        foreach (var device in devices)
        {
            var busy = device.NvidiaHandle != 0 && DeviceUtilization(device.NvidiaHandle, out var utilization) == 0
                ? utilization.Gpu : ReadCounter(device.Path, "gpu_busy_percent");
            total.Add(busy);
            external.Add(!attributed ? null : workers.Count == 1 || busy == 0 ? busy
                : device.NvidiaHandle != 0 ? ExternalNvidia(device.NvidiaHandle, workers) : null);
        }
        lastSample = (ulong)now.ToUnixTimeMilliseconds() * 1000;
        return (devices.Select(device => device.Memory).ToArray(), Highest(total), Highest(external));
    }

    private Gpu[]? ReadDevices()
    {
        FileSystemInfo[] entries;
        try { entries = new DirectoryInfo(Pci).GetFileSystemInfos(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        var devices = new List<Gpu>();
        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            var path = entry.FullName;
            var type = LinuxObservation.ReadText(Path.Combine(path, "class"));
            if (type is null) return null;
            if (!type.StartsWith("0x03", StringComparison.Ordinal) && !type.StartsWith("0x12", StringComparison.Ordinal)) continue;
            var vendor = LinuxObservation.ReadText(Path.Combine(path, "vendor"))?.Trim();
            var product = LinuxObservation.ReadText(Path.Combine(path, "device"))?.Trim();
            var nvidia = vendor == "0x10de" ? NvidiaDevice(entry.Name) : 0;
            long? total = ReadCounter(path, "mem_info_vram_total");
            long? used = ReadCounter(path, "mem_info_vram_used");
            if (nvidia != 0 && DeviceMemoryInfo(nvidia, out var memory) == 0 && memory.Total <= long.MaxValue && memory.Used <= memory.Total)
            {
                total = (long)memory.Total;
                used = (long)memory.Used;
            }
            devices.Add(new(path, new(entry.Name, $"{vendor}:{product}", false, total, used), nvidia));
        }
        return devices.ToArray();
    }

    private nint NvidiaDevice(string pciId)
    {
        if (!triedNvml)
        {
            triedNvml = true;
            try { nvidiaAvailable = Initialize() == 0; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        }
        return nvidiaAvailable && DeviceByPciId(pciId, out var device) == 0 ? device : 0;
    }

    private unsafe double? ExternalNvidia(nint device, HashSet<int> workers)
    {
        if (lastSample == 0) return null;
        uint count = 0;
        int status;
        try { status = ProcessUtilization(device, null, ref count, lastSample); }
        catch (EntryPointNotFoundException) { return null; }
        if (status == NotFound) return null;
        if (status != InsufficientSize || count is 0 or > 4096) return null;
        var samples = new ProcessSample[count];
        fixed (ProcessSample* data = samples)
            if (ProcessUtilization(device, data, ref count, lastSample) != 0) return null;
        return samples.AsSpan(0, (int)count).ToArray().Where(sample => !workers.Contains((int)sample.Pid))
            .GroupBy(sample => sample.Timestamp).Select(group => Math.Min(100.0, group.Sum(sample => (double)sample.Compute)))
            .DefaultIfEmpty().Max();
    }

    private static long? ReadCounter(string path, string name) =>
        long.TryParse(LinuxObservation.ReadText(Path.Combine(path, name)), out var value) && value >= 0 ? value : null;

    private static double? Highest(List<double?> values)
    {
        var highest = values.OfType<double>().DefaultIfEmpty().Max();
        return highest > 0 || values.All(value => value.HasValue) ? Math.Clamp(highest, 0, 100) : null;
    }

    public void Dispose()
    {
        if (nvidiaAvailable) Shutdown();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessSample { public uint Pid; public ulong Timestamp; public uint Compute, Memory, Encoder, Decoder; }

    [DllImport(Nvml, EntryPoint = "nvmlInit_v2")]
    private static extern int Initialize();
    [DllImport(Nvml, EntryPoint = "nvmlShutdown")]
    private static extern int Shutdown();
    [DllImport(Nvml, EntryPoint = "nvmlDeviceGetHandleByPciBusId_v2", CharSet = CharSet.Ansi)]
    private static extern int DeviceByPciId(string id, out nint device);
    [DllImport(Nvml, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int DeviceMemoryInfo(nint device, out Memory memory);
    [DllImport(Nvml, EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int DeviceUtilization(nint device, out Utilization utilization);
    [DllImport(Nvml, EntryPoint = "nvmlDeviceGetProcessUtilization")]
    private static extern unsafe int ProcessUtilization(nint device, ProcessSample* samples, ref uint count, ulong since);
}
