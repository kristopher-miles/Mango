using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mango.Providers;
using Microsoft.AspNetCore.Http;

internal static class VideoChecks
{
    public static async Task RunAsync(string directory)
    {
        var video = true;
        var nestedMetadata = true;
        var endpoint = new ProviderEndpoint(Guid.NewGuid(), ProviderProfile.Generic, ProviderMode.Attached,
            "http://127.0.0.1:1", ProviderSecrets.Protect("native-video-fixture-secret"), null, null);
        JsonObject? expected = null;
        var sent = 0;
        using var http = new HttpClient(new Fixture(async message =>
        {
            if (message.Headers.Authorization?.Parameter != "native-video-fixture-secret") throw new Exception("Provider authentication lost");
            if (message.RequestUri!.AbsolutePath == "/api/v1/models")
                return Reply(JsonSerializer.Serialize(new { models = new[] { new { key = "native", type = "llm",
                    input_modalities = nestedMetadata ? null : video ? new[] { "text", "image", "video" } : new[] { "text", "image" },
                    architecture = new { input_modalities = nestedMetadata ? video ? new[] { "text", "image", "video" } : new[] { "text", "image" } : null },
                    loaded_instances = new[] { new { id = "instance", config = new { context_length = 250000 } } } } } }));
            var actual = JsonNode.Parse(await message.Content!.ReadAsStringAsync())!.AsObject();
            if (!JsonNode.DeepEquals(expected, actual)) throw new Exception("Video bytes, URL, content order or provider options changed");
            sent++;
            return Reply("""{"choices":[{"message":{"content":"fixture accepted original video"}}]}""");
        }));
        var adapter = new LmStudioAdapter(http, endpoint);
        var model = (await adapter.InspectAsync(default)).Models.Single();
        if (!model.Inputs.Contains("video")) throw new Exception("Generic architecture video capability lost");
        nestedMetadata = false;
        if (!(await adapter.InspectAsync(default)).Models.Single().Inputs.Contains("video")) throw new Exception("Generic direct video capability lost");
        var sources = new List<string> { "data:video/mp4;base64,AAAA", "https://media.example.test/original-with-audio.mp4?token=opaque" };
        var clips = Environment.GetEnvironmentVariable("MANGO_TEST_VIDEO_DIR");
        if (clips is not null)
            foreach (var clip in Directory.GetFiles(clips, "*.mp4"))
                sources.Add("data:video/mp4;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(clip)));
        foreach (var source in sources)
        {
            var payload = new JsonObject { ["model"] = "native", ["max_tokens"] = 512,
                ["mm_processor_kwargs"] = new JsonObject { ["fps"] = 2, ["custom_provider_option"] = "keep" },
                ["provider_option"] = new JsonArray(1, 2), ["messages"] = new JsonArray(new JsonObject {
                    ["role"] = "user", ["provider_message_option"] = true, ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = "Before" },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,AAAA", ["detail"] = "low" } },
                        new JsonObject { ["type"] = "video_url", ["video_url"] = new JsonObject { ["url"] = source, ["provider_video_option"] = true } },
                        new JsonObject { ["type"] = "text", ["text"] = "After" }) }) };
            var context = Context(payload);
            using var request = await InferenceRequest.ReadAsync(InferenceOperation.Chat, context.Request, default);
            if (!request.Shape.Inputs.Contains("video") || request.Shape.MediaItems != 2) throw new Exception("Video should be one opaque media part");
            expected = payload.DeepClone().AsObject(); expected["model"] = "instance";
            var deployment = new Deployment(endpoint.Id, model, new("native", [], null, null, null, null, 0), true, false, null);
            await request.ForwardAsync(deployment, adapter, context, default);
            // Provider owns the actual media/context decision; synthetic token estimates never reject submission.
            await request.ForwardAsync(deployment with { Model = model with {
                Instances = [model.Instances.Single() with { Context = 32 }], ReportedMediaTokensPerItem = 1000000 } },
                adapter, context, default);
            var before = sent;
            try { await request.ForwardAsync(deployment with { Model = model with { Inputs = ["text", "image"] } }, adapter, context, default);
                throw new Exception("Vision-only provider accepted video"); }
            catch (ProviderFailure error) when (error.Status == 422) { }
            if (sent != before) throw new Exception("Unsupported video reached provider");
        }
        var oversized = Context(new JsonObject { ["model"] = "native", ["messages"] = new JsonArray() });
        oversized.Request.ContentLength = (long)ProviderLimits.MaxRequestBytes + 1;
        try { using var request = await InferenceRequest.ReadAsync(InferenceOperation.Chat, oversized.Request, default);
            throw new Exception("General transport safeguard disappeared"); }
        catch (ProviderFailure error) when (error.Status == 413) { }
        Console.WriteLine("General 64 MiB transport safeguard remains explicit; no proprietary header is required.");
        video = false;
        if ((await adapter.InspectAsync(default)).Models.Single().Inputs.Contains("video")) throw new Exception("Video capability did not correct on refresh");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var cancelHttp = new HttpClient(new Fixture(_ => throw new OperationCanceledException(cancelled.Token)));
        try { await new LmStudioAdapter(cancelHttp, endpoint).InspectAsync(cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        Console.WriteLine($"Native video passthrough passed for {sources.Count} inline/HTTP sources: exact content, order, original video bytes and processor/provider options; vision-only rejection and cancellation passed.");
    }
    private static DefaultHttpContext Context(JsonObject body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body.ToJsonString()));
        context.Response.Body = new MemoryStream();
        return context;
    }
    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellation) => send(message); }
}