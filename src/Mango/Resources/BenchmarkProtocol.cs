using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mango.Providers;

namespace Mango.Resources;

internal sealed record BenchmarkResult(TimeSpan Elapsed, int? PromptTokens, int? OutputTokens,
    TimeSpan? FirstToken, double? PromptMilliseconds, double? TokensPerSecond, int? CachedTokens, bool? ReusedCache,
    Workload Workload, bool ProviderGenerationRate = false);

internal static class BenchmarkProtocol
{
    private const int Output = 16;
    internal const string SpeedPass = "speed";
    internal const int SpeedContext = 256;
    internal const int SpeedOutput = 128;
    internal const string LegacyContextFailure = "The provider did not confirm the intended benchmark context was processed.";
    internal const string LegacyInputRejection = "The provider rejected the request parameters or input limits.";
    private const string SampleImage = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+xX2QAAAAASUVORK5CYII=";

    internal sealed class ChatCalibration
    {
        internal (int Low, int High)? Counts { get; set; }
    }

    public static Workload SampleWorkload(InferenceOperation operation) => operation switch
    {
        InferenceOperation.Images => new(operation, 512 * 512, Width: 512, Height: 512),
        InferenceOperation.Speech => new(operation, 60),
        InferenceOperation.Transcription => new(operation, 32_046),
        _ => new(operation, SpeedContext)
    };

    public static (string Name, Workload Workload)[] Plan(Deployment model, InferenceOperation operation, Workload limit)
    {
        if (operation is InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne)
        {
            var context = model.Context ?? throw new ProviderFailure(409, "Set a served context before benchmarking.");
            if (context > limit.Units)
                throw new ProviderFailure(409, "The local workload allowance must cover the full served context.");
            var full = new Workload(operation, context, limit.Items);
            return [("short", full with { Units = Math.Min(256, context) }), ("half", full with { Units = context / 2 }),
                ("full", full), ("reuse", full)];
        }
        if (operation == InferenceOperation.Images)
        {
            var width = Math.Clamp((int)Math.Sqrt(limit.Units), 1, 4096);
            var height = (int)Math.Clamp(limit.Units / width, 1, 4096);
            limit = limit with { Units = (long)width * height, Width = width, Height = height };
        }
        if (operation == InferenceOperation.Transcription)
        {
            if (limit.Units < 46)
                throw new ProviderFailure(409, "The benchmark needs room for a synthetic PCM audio file.");
            limit = limit with { Units = limit.Units & ~1L };
        }
        return [("warm", limit)];
    }

    public static async Task<BenchmarkResult> RunAsync(Deployment model, ProviderAdapter adapter, Workload workload,
        string pass, Action submitted, Action settled, CancellationToken cancellation, ChatCalibration? calibration = null)
    {
        var instance = model.Instance!;
        var operation = workload.Operation;
        int? promptTokens = null;
        int? outputTokens = null;
        TimeSpan? firstToken = null;
        TimeSpan? lastToken = null;
        double? promptMilliseconds = null;
        double? tokensPerSecond = null;
        int? cachedTokens = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(ProviderLimits.LifecycleTimeout);
        var token = timeout.Token;
        try
        {
            var (firstResponse, started) = await SubmitAsync(workload);
            using var initial = firstResponse;
            HttpResponseMessage? retryResponse = null;
            try { await ProviderAdapter.RequireInferenceSuccessAsync(initial, token, chat: operation == InferenceOperation.Chat); }
            catch (ProviderFailure error) when (RejectedInput(initial.StatusCode) && !error.AllocationFailure)
            {
                var fallback = operation switch
                {
                    InferenceOperation.Chat when (pass is "short" or SpeedPass) && model.Model.Inputs.Contains("image") =>
                        SampleWorkload(operation) with { MediaItems = 1 },
                    InferenceOperation.Chat when pass == "full" && workload.Units >= 100 =>
                        workload with { Units = workload.Units - Math.Min(64, workload.Units / 100) },
                    InferenceOperation.Speech when workload.Units > SampleWorkload(operation).Units => SampleWorkload(operation),
                    _ => workload
                };
                if (fallback == workload)
                {
                    if (operation == InferenceOperation.Speech)
                        throw new ProviderFailure(error.Status, $"The provider rejected the speech benchmark sample ({workload.Units} characters).");
                    throw;
                }
                initial.Dispose();
                workload = fallback;
                (retryResponse, started) = await SubmitAsync(workload);
            }
            using var retry = retryResponse;
            var response = retry ?? initial;
            try
            {
                if (retry is not null)
                    await ProviderAdapter.RequireInferenceSuccessAsync(retry, token, chat: operation == InferenceOperation.Chat);
            }
            catch (ProviderFailure error) when (RejectedInput(response.StatusCode) && !error.AllocationFailure)
            {
                var reason = operation switch
                {
                    InferenceOperation.Chat when workload.MediaItems != 0 => "The provider rejected both text-only and image benchmark inputs.",
                    InferenceOperation.Chat => $"The provider rejected the full-context benchmark with the target reduced to {workload.Units} tokens.",
                    _ => $"The provider rejected the speech benchmark sample ({workload.Units} characters)."
                };
                throw new ProviderFailure(error.Status, reason);
            }
            if (operation == InferenceOperation.Chat && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
                var terminal = false;
                while (await reader.ReadLineAsync(token) is { } line)
                {
                    if (!line.StartsWith("data: ", StringComparison.Ordinal))
                        continue;
                    if (line == "data: [DONE]")
                    {
                        terminal = true;
                        break;
                    }
                    using var document = JsonDocument.Parse(line.AsMemory(6));
                    var body = document.RootElement;
                    if (body.Get("error") is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } error)
                    {
                        if (ProviderAdapter.IsAllocationFailure(error.GetRawText()))
                            throw new ProviderFailure(503, "The provider could not allocate benchmark memory.", allocationFailure: true);
                        throw new ProviderFailure(502, "The provider reported an error during the benchmark.");
                    }
                    if (body.Get("choices").Items().Any(item =>
                        item.Get("delta").Text("content") is { Length: > 0 } ||
                        item.Get("delta").Text("reasoning_content") is { Length: > 0 }))
                    {
                        lastToken = Stopwatch.GetElapsedTime(started);
                        firstToken ??= lastToken;
                    }
                    (promptTokens, outputTokens, promptMilliseconds, tokensPerSecond, cachedTokens) =
                        ReadMetrics(body, (promptTokens, outputTokens, promptMilliseconds, tokensPerSecond, cachedTokens));
                }
                if (!terminal)
                    throw new ProviderFailure(502, "The benchmark stream ended before the provider reported completion.");
            }
            else if (operation is InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne ||
                pass == SpeedPass && operation is InferenceOperation.Images or InferenceOperation.Transcription)
            {
                var body = await ProviderAdapter.ReadBoundedAsync(response.Content, ProviderLimits.MaxRequestBytes, token);
                using var document = JsonDocument.Parse(body);
                var payload = document.RootElement;
                (promptTokens, outputTokens, promptMilliseconds, tokensPerSecond, cachedTokens) = ReadMetrics(payload, default);
                if (pass == SpeedPass && (operation switch
                    {
                        InferenceOperation.Embeddings => !payload.Get("data").Items().Any(item =>
                            item.Get("embedding").ValueKind == JsonValueKind.Array && item.Get("embedding").GetArrayLength() > 0),
                        InferenceOperation.SystemOne => payload.Get("answers").Get("benchmark").ValueKind is
                            JsonValueKind.Undefined or JsonValueKind.Null,
                        InferenceOperation.Images => !payload.Get("data").Items().Any(item =>
                            item.Text("b64_json") is { Length: > 0 } || item.Text("url") is { Length: > 0 }),
                        InferenceOperation.Transcription => payload.Text("text") is null,
                        _ => false
                    }))
                {
                    settled();
                    throw new ProviderFailure(502, "The provider did not return a result for the benchmark request.");
                }
            }
            else
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                if ((pass == SpeedPass || operation == InferenceOperation.Speech) &&
                    (response.Content.Headers.ContentType?.MediaType == "application/json" ||
                    await stream.ReadAsync(new byte[1], token) == 0))
                {
                    settled();
                    throw new ProviderFailure(502, "The provider did not return audio for the benchmark request.");
                }
                await stream.CopyToAsync(Stream.Null, token);
            }
            settled();
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (pass != SpeedPass && workload.MediaItems == 0 &&
                operation is (InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne))
            {
                var reserved = operation == InferenceOperation.Embeddings ? 0 : operation == InferenceOperation.Chat ? Output : 128;
                var target = workload.Units - reserved;
                var rows = operation == InferenceOperation.Embeddings ? workload.Items : 1;
                var minimum = rows * Math.Max(1, target - Math.Max(16, target / 20));
                var maximum = rows * target;
                if (target > 0 && (promptTokens is null || promptTokens > maximum || promptTokens < minimum))
                    throw new ProviderFailure(502, promptTokens is null
                        ? $"The provider did not report benchmark input usage. Expected {minimum}–{maximum} tokens."
                        : $"The provider processed {promptTokens} benchmark input tokens. Expected {minimum}–{maximum}.");
            }
            if (operation == InferenceOperation.Chat && workload.MediaItems != 0 && promptTokens is { } measured)
                workload = workload with { Units = (long)measured + (pass == SpeedPass ? SpeedOutput : Output) };
            return new(elapsed, promptTokens, outputTokens, firstToken, promptMilliseconds,
                tokensPerSecond is > 0 ? tokensPerSecond : outputTokens is > 1 && firstToken is { } first && lastToken is { } last &&
                    last > first && (pass != SpeedPass || !StreamLooksBuffered(first, last))
                    ? (outputTokens - 1) / (last - first).TotalSeconds : null, cachedTokens,
                pass == "reuse" && workload.MediaItems == 0 && cachedTokens.HasValue ? cachedTokens > 0 : null,
                workload, ProviderGenerationRate: tokensPerSecond is > 0);
        }
        catch (JsonException)
        {
            throw new ProviderFailure(502, "The provider returned an invalid benchmark result.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ProviderFailure(504, "The local benchmark exceeded its time limit.");
        }

        async Task<(HttpResponseMessage Response, long Started)> SubmitAsync(Workload actual)
        {
            using HttpContent content = operation == InferenceOperation.Transcription ? Audio(instance.Id, actual)
                : JsonContent.Create(await PayloadAsync(model, adapter, actual, pass, token, calibration, ProbeChatAsync));
            await adapter.ConfirmDeploymentAsync(operation, model.Model, instance, token);
            var started = Stopwatch.GetTimestamp();
            submitted();
            var response = await adapter.ExecuteAsync(operation, content, token);
            if (!response.IsSuccessStatusCode)
                settled();
            return (response, started);
        }

        async Task<int?> ProbeChatAsync(JsonObject payload)
        {
            var probe = (JsonObject)payload.DeepClone();
            probe["stream"] = false;
            probe.Remove("stream_options");
            probe["max_tokens"] = 1;
            adapter.Prepare(InferenceOperation.Chat, probe);
            await adapter.ConfirmDeploymentAsync(InferenceOperation.Chat, model.Model, instance, token);
            using var content = JsonContent.Create(probe);
            submitted();
            using var response = await adapter.ExecuteAsync(InferenceOperation.Chat, content, token);
            if (!response.IsSuccessStatusCode)
                settled();
            if ((int)response.StatusCode is 400 or 404 or 405 or 415 or 422 or 501)
                return null;
            await ProviderAdapter.RequireInferenceSuccessAsync(response, token, chat: true);
            var data = await ProviderAdapter.ReadBoundedAsync(response.Content, ProviderLimits.MaxControlBytes, token);
            settled();
            try
            {
                using var document = JsonDocument.Parse(data);
                return ReadMetrics(document.RootElement, default).Item1;
            }
            catch (JsonException) { return null; }
        }
    }

    private static bool RejectedInput(System.Net.HttpStatusCode status) => (int)status is 400 or 413 or 422;

    // A short warm prompt followed by one late burst cannot separate provider decode from buffering.
    internal static bool StreamLooksBuffered(TimeSpan? first, TimeSpan? last) =>
        first is { TotalSeconds: >= 2 } start && last is { } end && end - start < start / 8;

    internal static (int?, int?, double?, double?, int?) ReadMetrics(JsonElement body,
        (int? Prompt, int? Output, double? Milliseconds, double? Rate, int? Cache) previous)
    {
        var usage = body.Get("usage");
        var timings = body.Get("timings");
        var cached = Nonnegative(usage.Get("prompt_tokens_details").Get("cached_tokens")) ?? Nonnegative(timings.Get("cache_n"));
        var decoded = Nonnegative(timings.Get("predicted_n"));
        var output = Nonnegative(usage.Get("completion_tokens")) ?? decoded ?? previous.Output;
        var decodeMilliseconds = Number(timings.Get("predicted_ms"));
        var rate = Number(timings.Get("predicted_per_second"));
        if (rate is not > 0 && decoded is > 0 && decodeMilliseconds is > 0)
            rate = decoded.Value * 1000d / decodeMilliseconds.Value;
        if (rate is not > 0)
        {
            var metrics = body.Get("metrics");
            var generationMilliseconds = Number(metrics.Get("generation_time_ms"));
            var interTokenMilliseconds = Number(metrics.Get("mean_itl_ms"));
            if (generationMilliseconds is > 0 && output is > 1)
                rate = (output.Value - 1d) * 1000d / generationMilliseconds.Value;
            else if (interTokenMilliseconds is > 0)
                rate = 1000d / interTokenMilliseconds.Value;
        }
        return (Nonnegative(usage.Get("prompt_tokens")) ?? Nonnegative(timings.Get("prompt_n")) ?? previous.Prompt,
            output,
            Number(timings.Get("prompt_ms")) ?? previous.Milliseconds,
            rate is > 0 and < double.PositiveInfinity ? rate : previous.Rate, cached ?? previous.Cache);
    }

    private static int? Nonnegative(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) && number >= 0 ? number : null;

    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
        && double.IsFinite(number) && number >= 0 ? number : null;

    private static async Task<JsonObject> PayloadAsync(Deployment model, ProviderAdapter adapter, Workload workload,
        string pass, CancellationToken cancellation, ChatCalibration? calibration, Func<JsonObject, Task<int?>> probeChat)
    {
        var operation = workload.Operation;
        var id = model.Instance!.Id;
        var prefix = pass switch { "short" => "Green", "half" => "Blue", _ => "Purple" };
        var payload = new JsonObject { ["model"] = id };
        switch (operation)
        {
            case InferenceOperation.Chat:
            {
                var message = new JsonObject { ["role"] = "user" };
                payload["messages"] = new JsonArray(message);
                payload["max_tokens"] = pass == SpeedPass ? SpeedOutput : Output;
                if (workload.MediaItems != 0)
                {
                    payload["stream"] = false;
                    message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Describe this image briefly." },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = SampleImage } });
                    break;
                }
                payload["stream"] = true;
                payload["stream_options"] = new JsonObject { ["include_usage"] = true };
                if (pass == SpeedPass)
                {
                    message["content"] = "List the numbers from 1 to 100 in order, one number per line.";
                    break;
                }
                if (workload.Items != 1)
                    payload["n"] = workload.Items;
                var target = (int)workload.Units - Output;
                var input = await FitAsync(target, prefix, async text =>
                {
                    message["content"] = text;
                    return await adapter.CountChatAsync(payload, cancellation);
                }, cancellation);
                message["content"] = input ?? await CalibratedChatPromptAsync(target, prefix, calibration, repeats =>
                {
                    message["content"] = prefix + Repeat(repeats);
                    return probeChat(payload);
                });
                break;
            }
            case InferenceOperation.Embeddings:
            {
                var input = pass == SpeedPass ? "A green tree grows beside a quiet river."
                    : await FitAsync((int)workload.Units, prefix, text => adapter.CountEmbeddingAsync(
                        JsonValue.Create(text)!, id, cancellation), cancellation) ?? GuessPrompt((int)workload.Units, prefix);
                payload["input"] = new JsonArray(Enumerable.Range(0, workload.Items)
                    .Select(_ => (JsonNode?)JsonValue.Create(input)).ToArray());
                break;
            }
            case InferenceOperation.SystemOne:
                payload["state"] = pass == SpeedPass ? "A green tree grows beside a quiet river."
                    : prefix + Repeat(Math.Max(1, (int)workload.Units - 132));
                payload["questions"] = new JsonObject
                {
                    ["benchmark"] = new JsonObject { ["type"] = "noul", ["instructions"] = "Is a tree described?" }
                };
                break;
            case InferenceOperation.Images:
                payload["prompt"] = "A small green circle on a plain gray background";
                payload["response_format"] = "b64_json";
                payload["size"] = $"{workload.Width}x{workload.Height}";
                payload["n"] = workload.Items;
                break;
            case InferenceOperation.Speech:
                payload["input"] = Repeat(Math.Max(1, ((int)workload.Units + 5) / 6))[..(int)workload.Units];
                break;
        }
        adapter.Prepare(operation, payload);
        return payload;
    }

    private static async Task<string> CalibratedChatPromptAsync(int target, string prefix, ChatCalibration? calibration,
        Func<int, Task<int?>> measure)
    {
        const int shortProbe = 16;
        const int longProbe = 64;
        if (calibration?.Counts is not { } counts)
        {
            if (await measure(shortProbe) is not { } low || await measure(longProbe) is not { } high || high <= low)
                return GuessPrompt(target, prefix);
            counts = (low, high);
            if (calibration is not null)
                calibration.Counts = counts;
        }
        var repeats = shortProbe + (target - 2d - counts.Low) * (longProbe - shortProbe) / (counts.High - counts.Low);
        return prefix + Repeat((int)Math.Clamp(repeats, 1, ProviderLimits.MaxContext * 2d));
    }

    private static string GuessPrompt(int target, string prefix) => prefix + Repeat(Math.Max(1, target - 12));

    private static async Task<string?> FitAsync(int target, string prefix, Func<string, Task<int?>> count, CancellationToken cancellation)
    {
        if (target < 16)
            throw new ProviderFailure(409, "The context is too small for the synthetic prompt and reserved output.");
        var low = 1;
        var high = target;
        var best = "";
        while (low <= high)
        {
            cancellation.ThrowIfCancellationRequested();
            var middle = low + (high - low) / 2;
            var prompt = prefix + Repeat(middle);
            var measured = await count(prompt);
            if (measured is null)
                return null;
            if (measured <= target)
            {
                best = prompt;
                if (measured >= target - 2)
                    break;
                low = middle + 1;
            }
            else
                high = middle - 1;
        }
        if (best.Length == 0)
            throw new ProviderFailure(409, "The provider's prompt template does not fit the benchmark context.");
        return best;
    }

    private static string Repeat(int count) => string.Concat(Enumerable.Repeat(" mango", count));

    private static MultipartFormDataContent Audio(string model, Workload workload)
    {
        var pcmBytes = Math.Max(2, (int)(workload.Units - 44) & ~1);
        var wav = new byte[44 + pcmBytes];
        using var stream = new MemoryStream(wav);
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write("RIFF"u8); writer.Write(wav.Length - 8);
        writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(pcmBytes);
        var tone = Enumerable.Range(0, 3200).Select(index => (short)(
            6000 * Math.Sin(index * 2 * Math.PI * 180 / 16000) * Math.Sin(index * Math.PI / 3200))).ToArray();
        for (var offset = 44; offset < wav.Length; offset += sizeof(short))
            writer.Write(tone[(offset - 44) / sizeof(short) % tone.Length]);
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "benchmark.wav");
        form.Add(new StringContent(model), "model");
        return form;
    }
}
