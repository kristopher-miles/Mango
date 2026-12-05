using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Globalization;

namespace Mango.Providers;

internal static class VideoFrames
{
    internal const int MaxFrames = 16;
    private const string Prefix = "data:video/mp4;base64,";
    private static readonly SemaphoreSlim Decoding = new(1, 1);
    internal static string? Decoder
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("MANGO_FFMPEG");
            var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            var candidates = configured is not null ? new[] { configured } : new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mango", "media", name),
                Path.Combine(AppContext.BaseDirectory, name) };
            return candidates.FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path) && File.Exists(Probe(path)));
        }
    }
    private static string Probe(string decoder) => Path.Combine(Path.GetDirectoryName(decoder)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    private static async Task CheckDurationAsync(string decoder, string input, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(Probe(decoder)) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-v", "error", "-protocol_whitelist", "file,pipe", "-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0", "-show_entries", "format=duration",
            "-of", "default=noprint_wrappers=1:nokey=1", input }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0 || !double.TryParse((await output).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) ||
                !double.IsFinite(duration) || duration <= 0 || duration > 16)
                throw new ProviderFailure(422, "Video duration must be known and at most 16 seconds. Split longer clips explicitly; no tail is omitted.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new ProviderFailure(422, "Video duration probing exceeded 10 seconds."); }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); } }
    }

    internal static string Validate(JsonObject part)
    {
        var node = part["video_url"];
        var value = (node is JsonObject obj ? obj["url"] : node)?.ToString();
        if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal) || value.Length > 48 * 1024 * 1024)
            throw new ProviderFailure(422, "Video requires an inline data:video/mp4;base64 MP4, up to 36 MiB. Remote video URLs are unsupported.");
        return value[Prefix.Length..];
    }

    internal static async Task ExpandAsync(JsonObject payload, CancellationToken cancellation)
    {
        var decoder = Decoder ?? throw new ProviderFailure(422,
            "Video frame decoding is unavailable. Install ffmpeg beside Mango or set MANGO_FFMPEG to its absolute path and refresh Strata.");
        await Decoding.WaitAsync(cancellation);
        string? folder = null;
        try
        {
            folder = Directory.CreateTempSubdirectory("mango-video-").FullName;
            var total = 0L;
            foreach (var message in (payload["messages"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (message["content"] is not JsonArray parts) continue;
                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i] is not JsonObject part || part["type"]?.ToString() != "video_url") continue;
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(Validate(part)); }
                    catch (FormatException) { throw new ProviderFailure(400, "Video contains invalid base64."); }
                    var clipFolder = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
                    var input = Path.Combine(clipFolder, "clip.mp4");
                    await File.WriteAllBytesAsync(input, bytes, cancellation);
                    await CheckDurationAsync(decoder, input, cancellation);
                    var start = new ProcessStartInfo(decoder) { UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardError = true, RedirectStandardOutput = true };
                    foreach (var arg in new[] { "-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0", "-i", input,
                        "-map", "0:V:0", "-an", "-sn", "-dn", "-t", "16", "-vf", "fps=1,scale=768:768:force_original_aspect_ratio=decrease",
                        "-frames:v", "16", "-q:v", "3", Path.Combine(clipFolder, "%03d.jpg") }) start.ArgumentList.Add(arg);
                    using var process = Process.Start(start) ?? throw new ProviderFailure(422, "Video decoder could not start.");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    try
                    {
                        // Drain without retaining potentially large decoder diagnostics.
                        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                        await Task.WhenAll(errors, output, process.WaitForExitAsync(timeout.Token));
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                    { throw new ProviderFailure(422, "Video decoding exceeded 60 seconds."); }
                    finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); } }
                    var files = Directory.GetFiles(clipFolder, "*.jpg").Order(StringComparer.Ordinal).ToArray();
                    if (process.ExitCode != 0 || files.Length == 0)
                        throw new ProviderFailure(422, "The MP4 has no decodable video frames.");
                    parts.RemoveAt(i);
                    parts.Insert(i++, new JsonObject { ["type"] = "text", ["text"] =
                        "Video sampled at 1 fps; maximum duration 16 seconds; frames in chronological order, approximate timestamps. Audio omitted." });
                    for (var frame = 0; frame < files.Length; frame++)
                    {
                        var image = await File.ReadAllBytesAsync(files[frame], cancellation);
                        total += image.Length;
                        if (total > 16 * 1024 * 1024) throw new ProviderFailure(413, "Decoded video frames exceed 16 MiB.");
                        parts.Insert(i++, new JsonObject { ["type"] = "text", ["text"] = $"Frame {frame + 1}, approximately {frame}.5 seconds" });
                        parts.Insert(i++, new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject {
                            ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(image) } });
                    }
                    i--;
                }
            }
        }
        catch (Win32Exception) { throw new ProviderFailure(422, "The configured video decoder could not run."); }
        finally { try { if (folder is not null) Directory.Delete(folder, recursive: true); } finally { Decoding.Release(); } }
    }
}
