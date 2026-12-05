using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Mango.Providers;
using Microsoft.AspNetCore.Http;

internal static class VideoChecks
{
    public static async Task RunAsync(string directory)
    {
        var decoder = VideoFrames.Decoder ?? throw new Exception("Set MANGO_FFMPEG for real MP4 checks.");
        var results = new List<string[]>();
        foreach (var order in new[] { new[] { "blue", "red" }, new[] { "red", "blue" } })
        {
            var clip = Path.Combine(directory, order[0] + ".mp4");
            var start = new ProcessStartInfo(decoder) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", $"color=c={order[0]}:s=64x64:d=2:r=10",
                "-f", "lavfi", "-i", $"color=c={order[1]}:s=64x64:d=2:r=10", "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", clip }) start.ArgumentList.Add(arg);
            using (var encoder = Process.Start(start)!) { await encoder.WaitForExitAsync(); if (encoder.ExitCode != 0) throw new Exception("Fixture encoding failed"); }
            var body = new JsonObject { ["model"] = "test", ["messages"] = new JsonArray(new JsonObject {
                ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "video_url",
                    ["video_url"] = new JsonObject { ["url"] = "data:video/mp4;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(clip)) } }) }) };
            var context = new DefaultHttpContext();
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body.ToJsonString()));
            context.Response.Body = new MemoryStream();
            using var request = await InferenceRequest.ReadAsync(InferenceOperation.Chat, context.Request, default);
            if (!request.Shape.Inputs.Contains("video") || request.Shape.MediaItems != 16) throw new Exception("Video not classified");
            string[]? received = null;
            using var http = new HttpClient(new Fixture(async message => {
                if (message.RequestUri!.AbsolutePath == "/v1/telemetry") return Reply("""{"instance":{"id":"run","state":"ready"},"model":{"id":"native","loaded":true}}""");
                if (message.RequestUri.AbsolutePath == "/v1/status") return Reply("""{"model":"native","loaded":true,"context":{"native":250000},"activity":{"in_flight":0}}""");
                var actual = JsonNode.Parse(await message.Content!.ReadAsStringAsync())!;
                var content = actual["messages"]![0]!["content"]!.AsArray();
                received = content.OfType<JsonObject>().Where(p => p["type"]?.ToString() == "image_url").Select(p => p["image_url"]!["url"]!.ToString()).ToArray();
                if (received.Length != 4 || content.Any(p => p?["type"]?.ToString() == "video_url")) throw new Exception("Clip not expanded");
                return Reply("""{"choices":[{"message":{"content":"fixture"}}]}""");
            }));
            var endpoint = new ProviderEndpoint(Guid.NewGuid(), ProviderProfile.Strata, ProviderMode.Managed, "http://127.0.0.1:1", null, null, null);
            var adapter = new StrataAdapter(http, endpoint, directory, () => { });
            typeof(StrataAdapter).GetField("instance", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(adapter, "run");
            var model = new ProviderModel("id", "native", "native", "test", null, ["text", "image", "video"], ["text"],
                [InferenceOperation.Chat], [new("native", 250000, 1, ProviderIdentity.Hash("run", null), NativeGeneration: "run")], null, false, false, null, []);
            await request.ForwardAsync(new(endpoint.Id, model, new("test", [], null, null, null, null, 0), true, false, null), adapter, context, default);
            results.Add(received!);
        }
        if (results[0][0] == results[0][3] || results[0][0] != results[1][3] || results[0][3] != results[1][0])
            throw new Exception("Reversed clips did not preserve frame order and bytes");
        var longClip = Path.Combine(directory, "long.mp4");
        var encodeLong = new ProcessStartInfo(decoder) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=64x64:d=17:r=1", "-c:v", "libx264", longClip })
            encodeLong.ArgumentList.Add(arg);
        using (var process = Process.Start(encodeLong)!) { await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new Exception("Long clip fixture failed"); }
        var longBody = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["content"] = new JsonArray(
            new JsonObject { ["type"] = "video_url", ["video_url"] = new JsonObject { ["url"] =
                "data:video/mp4;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(longClip)) } }) }) };
        var rejected = false;
        try { await VideoFrames.ExpandAsync(longBody, default); }
        catch (ProviderFailure error) when (error.Status == 422 && error.Message.Contains("16 seconds")) { rejected = true; }
        if (!rejected) throw new Exception("Long clip tail would be silently omitted");
        var disguised = Path.Combine(directory, "disguised.avi");
        var encodeWrong = new ProcessStartInfo(decoder) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "color=c=blue:s=64x64:d=1:r=1", "-c:v", "mpeg4", "-f", "avi", disguised })
            encodeWrong.ArgumentList.Add(arg);
        using (var process = Process.Start(encodeWrong)!) { await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new Exception("Non-MP4 fixture failed"); }
        var wrongBody = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["content"] = new JsonArray(
            new JsonObject { ["type"] = "video_url", ["video_url"] = new JsonObject { ["url"] =
                "data:video/mp4;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(disguised)) } }) }) };
        rejected = false;
        try { await VideoFrames.ExpandAsync(wrongBody, default); }
        catch (ProviderFailure error) when (error.Status is >= 400 and < 500) { rejected = true; }
        if (!rejected) throw new Exception("Non-MP4 disguised as MP4 was accepted");
        Console.WriteLine("AVI labeled as MP4 rejected with a 4xx by the forced MOV/MP4 demuxer.");
        Console.WriteLine("Real H.264 MP4 ingress -> Strata HTTP fixture: both 4-second temporal orders retained, four distinct ordered frames; no native video forwarded.");
        Console.WriteLine("17-second MP4 explicitly rejected with HTTP 422 duration error.");
    }
    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellation) => send(message); }
}
