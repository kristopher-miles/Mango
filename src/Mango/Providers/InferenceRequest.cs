using System.Diagnostics;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mango.Peers;
using Mango.Logging;
using Mango.Resources;
using Microsoft.AspNetCore.Http.Features;

namespace Mango.Providers;

internal sealed record ProviderExecution(string DeploymentId, string InstanceFingerprint, InferenceOperation Operation,
    long AliasRevision, int? PromptTokens, string? PromptCountSource, TimeSpan ProviderHeaders,
    TimeSpan? FirstOutput, TimeSpan Elapsed, TimeSpan? Preparation = null, TimeSpan? FirstToken = null,
    int? ContextTokens = null, int? OutputTokens = null, double? TokensPerSecond = null, long? OutputBytes = null,
    double? AudioSeconds = null);

internal sealed record RequestUsage(int? PromptTokens = null, int? OutputTokens = null, int? CachedTokens = null,
    double? TokensPerSecond = null, bool EstimatedRate = false, double? FirstTokenMilliseconds = null,
    bool EstimatedFirstToken = false);

internal sealed record InferenceShape(string Alias, InferenceOperation Operation, string[] Inputs, bool Tools,
    bool Structured, long PromptUnits, int OutputUnits, int MediaItems, int Items, long WorkUnits,
    int? Dimensions, string? Encoding, bool CanCountPrompt = false)
{
    public Workload Demand(int? context) => new(Operation,
        Operation is InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne
            ? context ?? ProviderLimits.MaxContext : WorkUnits, Items, MediaItems);

    public bool Fits(string[] inputs, bool tools, bool structured) => FitRejection(inputs, tools, structured) is null;

    public string? FitRejection(string[] inputs, bool tools, bool structured)
    {
        if (!Inputs.All(inputs.Contains)) return "The deployment does not support the requested input modalities.";
        if (Tools && !tools) return "The deployment does not support tool calls.";
        return Structured && !structured ? "The deployment does not support structured responses." : null;
    }

    public bool FitsEstimatedContext(long? context, int? mediaTokens)
    {
        if (Operation is not (InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne))
            return true;
        return context is > 0 && (MediaItems == 0 || mediaTokens is > 0) &&
            PromptUnits + (long)MediaItems * mediaTokens.GetValueOrDefault() + OutputUnits <= context;
    }

    public bool OutputExceedsContext(LimitSource? source, int? context) => source == LimitSource.Reported && OutputUnits > context;

    public bool Valid => ProviderIdentity.ValidIdentifier(Alias) && Enum.IsDefined(Operation) &&
        Inputs is { Length: <= 4 } && Inputs.All(input => input is "text" or "image" or "audio" or "video") &&
        PromptUnits is >= 0 and <= 128L * ProviderLimits.MaxRequestBytes && OutputUnits >= 0 &&
        MediaItems is >= 0 and <= ProviderLimits.MaxRequestBytes && Items is >= 1 and <= ProviderLimits.MaxRequestBytes &&
        WorkUnits is >= 1 and <= ProviderLimits.MaxRequestBytes && Encoding is null or "float" or "base64" &&
        Dimensions is null or > 0;
}

internal sealed class InferenceRequest(InferenceOperation operation, string alias, JsonObject? json, IFormCollection? form)
    : IDisposable
{
    private const int MaxBatch = 128;
    private const int MaxImagePixels = 4096 * 4096;
    private const int MaxSpeechCharacters = 4096;
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private HttpContent? outbound;
    public string Alias { get; } = alias;
    public InferenceOperation Operation => operation;
    public string? SessionHash { get; private init; }
    public bool Submitted { get; private set; }
    public bool Settled { get; private set; }
    public bool RejectedBeforeInference { get; private set; }
    public long Bytes { get; private set; }
    public InferenceShape Shape { get; private set; } = null!;
    private volatile RequestUsage usage = new();
    public RequestUsage Usage => usage;
    private Func<double>? requestAge;
    private Action? usageChanged;

    public void TrackUsage(Func<double> ageMilliseconds, Action changed)
    {
        requestAge ??= ageMilliseconds;
        usageChanged ??= changed;
    }

    internal OutputMetrics MeasureOutput(long sent, string? mediaType) => new(operation, sent, mediaType, this);

    public void ResetAttemptUsage() => usage = new();

    public string[] Prefixes()
    {
        if (operation != InferenceOperation.Chat || json?["messages"] is not JsonArray messages)
            return [];
        using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(json["tools"]);
        Append(json["tool_choice"]);
        Append(json["response_format"]);
        Append(json["reasoning_effort"]);
        Append(json["chat_template_kwargs"]);
        const int maxPrefixes = 64;
        var hashes = new Queue<string>(maxPrefixes);
        foreach (var message in messages)
        {
            Append(message);
            if (message is JsonObject row && String(row["role"]) is "user" or "tool" or "function")
            {
                if (hashes.Count == maxPrefixes)
                    hashes.Dequeue();
                hashes.Enqueue(Convert.ToHexString(prefix.GetCurrentHash()));
            }
        }
        return hashes.ToArray();

        // Hash the tree in place. Object order can change between turns and a single
        // inline image can be larger than the rest of the conversation combined.
        void Append(JsonNode? node)
        {
            prefix.AppendData([(byte)(node?.GetValueKind() ?? JsonValueKind.Null)]);
            switch (node)
            {
                case JsonObject obj:
                    Length(obj.Count);
                    foreach (var (key, value) in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        Length(key.Length);
                        prefix.AppendData(MemoryMarshal.AsBytes(key.AsSpan()));
                        Append(value);
                    }
                    break;
                case JsonArray array:
                    Length(array.Count);
                    foreach (var value in array) Append(value);
                    break;
                case JsonValue scalar:
                    if (scalar.TryGetValue<JsonElement>(out var element))
                    {
                        var raw = JsonMarshal.GetRawUtf8Value(element);
                        if (element.ValueKind != JsonValueKind.String || !raw.Contains((byte)'\\'))
                        {
                            if (element.ValueKind == JsonValueKind.String) raw = raw[1..^1];
                            Length(raw.Length);
                            prefix.AppendData(raw);
                            break;
                        }
                    }
                    var bytes = Encoding.UTF8.GetBytes(String(scalar) ?? scalar.ToJsonString());
                    Length(bytes.Length);
                    prefix.AppendData(bytes);
                    break;
            }
        }

        void Length(int value)
        {
            Span<byte> size = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(size, value);
            prefix.AppendData(size);
        }
    }

    private static Workload ImageDemand(JsonObject payload)
    {
        var width = BoundedInt(payload["width"], 4096, 4096);
        var height = BoundedInt(payload["height"], 4096, 4096);
        if (String(payload["size"])?.Split('x') is [var wide, var high] && int.TryParse(wide, out var w) &&
            int.TryParse(high, out var h) && w is > 0 and <= 4096 && h is > 0 and <= 4096)
            (width, height) = (w, h);
        return new(InferenceOperation.Images, (long)width * height, BoundedInt(payload["n"], 1, 10));
    }

    private static int BoundedInt(JsonNode? value, int fallback, int max) =>
        value is JsonValue item && item.TryGetValue<int>(out var number) && number is > 0 && number <= max ? number : fallback;

    private static readonly string[] ChatFields = ("model messages stream stream_options max_tokens max_completion_tokens " +
        "temperature top_p top_k min_p typical_p frequency_penalty presence_penalty repetition_penalty repeat_penalty " +
        "stop seed n logprobs top_logprobs logit_bias response_format tools tool_choice parallel_tool_calls " +
        "reasoning_effort chat_template_kwargs user").Split(' ');
    private static readonly string[] EmbeddingFields = ["model", "input", "dimensions", "encoding_format", "user"];
    private static readonly string[] ImageFields = ("model prompt n size width height response_format " +
        "seed steps guidance negative_prompt stream user").Split(' ');
    private static readonly string[] SpeechFields = ["model", "input", "voice", "speed", "response_format",
        "stream_format", "instructions", "language"];
    private static readonly string[] DecisionFields = ["model", "state", "questions", "files", "images"];
    private static readonly string[] TranscriptionFields = ["model", "language", "response_format", "timestamp_granularities[]"];
    private static readonly string[] MessageFields = ["role", "content", "name", "tool_calls", "tool_call_id",
        "function_call", "refusal", "reasoning_content"];

    public static async Task<InferenceRequest> ReadAsync(InferenceOperation operation, HttpRequest request,
        CancellationToken cancellation)
    {
        // Inspect authorized image chat before applying the general byte bound.
        var imageChatAllowed = operation == InferenceOperation.Chat &&
            InferenceAccess.Of(request.HttpContext)?.Allows(InferenceScope.ImageInput) != false;
        long? requestLimit = imageChatAllowed ? null : ProviderLimits.MaxRequestBytes;
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = requestLimit;
        if (requestLimit is { } max && request.ContentLength > max)
            throw new ProviderFailure(413, "The inference request exceeds Mango's request size limit.");
        try
        {
            if (operation == InferenceOperation.Transcription)
            {
                if (!request.HasFormContentType || request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
                    throw new ProviderFailure(415, "Transcription requires a multipart audio file.");
                var form = await request.ReadFormAsync(cancellation);
                if (form.Files.Count != 1 || form.Files[0].Name != "file" ||
                    form.Files[0].Length is < 1 or > ProviderLimits.MaxAudioBytes)
                    throw new ProviderFailure(400, "Include one nonempty audio file within the upload limit.");
                foreach (var entry in form)
                    if (!TranscriptionFields.Contains(entry.Key, StringComparer.Ordinal) ||
                        entry.Value.Count != 1 && !entry.Key.EndsWith("[]", StringComparison.Ordinal))
                        throw new ProviderFailure(400, "The transcription form contains an unsupported or repeated field.");
                var audio = new InferenceRequest(operation, RequireIdentifier(form["model"].ToString()), null, form)
                    { SessionHash = ReadSessionHash(request.Headers) };
                audio.SetShape(request.ContentLength ?? form.Files[0].Length + form.Sum(entry => entry.Value.ToString().Length * 4L) + 4096);
                return audio;
            }
            if (!request.HasJsonContentType())
                throw new ProviderFailure(415, "This operation requires an application/json request body.");
            var payload = await JsonNode.ParseAsync(request.Body, cancellationToken: cancellation) as JsonObject
                ?? throw new ProviderFailure(400, "Send a JSON object.");
            var bytes = request.ContentLength ?? Encoding.UTF8.GetByteCount(payload.ToJsonString(WireJson));
            if (imageChatAllowed && bytes > ProviderLimits.MaxRequestBytes && !HasChatImage(payload))
                throw new ProviderFailure(413, "The inference request exceeds Mango's request size limit.");
            LogCapture.Of(request.HttpContext)?.ExcludeCredentialFields(payload);
            if (operation is not (InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne))
                RequireFields(payload, operation switch
            {
                InferenceOperation.Chat => ChatFields,
                InferenceOperation.Embeddings => EmbeddingFields,
                InferenceOperation.Images => ImageFields,
                InferenceOperation.Speech => SpeechFields,
                _ => DecisionFields
            });
            RequireMediaScope(request.HttpContext, operation, payload);
            var result = new InferenceRequest(operation, RequireIdentifier(String(payload["model"])), payload, null)
                { SessionHash = ReadSessionHash(request.Headers, operation == InferenceOperation.Chat ? payload : null) };
            result.SetShape(bytes);
            return result;
        }
        catch (JsonException)
        {
            throw new ProviderFailure(400, "The inference body contains invalid JSON.");
        }
        catch (ArgumentException)
        {
            throw new ProviderFailure(400, "The inference body contains invalid or duplicate fields.");
        }
        catch (InvalidDataException)
        {
            throw new ProviderFailure(400, "The transcription form is invalid or exceeds the upload limits.");
        }
    }

    private static string? ReadSessionHash(IHeaderDictionary headers, JsonObject? chat = null)
    {
        // Consume OpenRouter's routing field before either the peer or provider body is built.
        if (chat is not null)
        {
            if (chat.Remove("session_id", out var node) && node is not null)
            {
                var id = String(node) ?? throw new ProviderFailure(400, "session_id must be a string.");
                if (Hash(id, "session_id") is { } bodySession) return bodySession;
            }
            var header = headers["X-Session-ID"];
            if (header.Count > 1)
                throw new ProviderFailure(400, "Send only one X-Session-ID header.");
            if (Hash(header.ToString(), "X-Session-ID") is { } headerSession) return headerSession;
        }
        return Hash(headers["Mango-Session"].ToString(), "Mango-Session");

        static string? Hash(string value, string field)
        {
            if (value.Length > 256)
                throw new ProviderFailure(400, $"{field} may contain up to 256 characters.");
            return string.IsNullOrWhiteSpace(value) ? null : ProviderIdentity.Hash(value);
        }
    }

    private static bool HasChatImage(JsonObject payload) => payload["messages"] is JsonArray messages &&
        messages.OfType<JsonObject>().Select(message => message["content"]).OfType<JsonArray>()
            .SelectMany(parts => parts.OfType<JsonObject>()).Any(part => IsChatImage(String(part["type"])));

    private static bool IsChatImage(string? kind) => kind is "image_url" or "input_image" or "image";

    private void SetShape(long bytes)
    {
        Bytes = Math.Max(1, bytes);
        if (operation == InferenceOperation.Images)
            CheckImage(json!);
        if (operation == InferenceOperation.Speech)
            CheckSpeech(json!);
        var rows = operation == InferenceOperation.Embeddings ? EmbeddingRows(json!) : [];
        var image = operation == InferenceOperation.Images ? ImageDemand(json!) : default;
        Shape = operation switch
        {
            InferenceOperation.Chat => ChatShape(json!, Alias),
            InferenceOperation.Embeddings => new(Alias, operation, ["text"], false, false,
                rows.Max(row => row is JsonArray sequence ? sequence.Count + 4 : Size(row) + 32),
                0, 0, rows.Length, 1,
                OptionalPositive(json!["dimensions"]), String(json["encoding_format"]) is "base64" ? "base64" :
                    json["encoding_format"] is null || String(json["encoding_format"]) == "float" ? "float" : null,
                CanCountPrompt: rows[0] is not JsonArray),
            InferenceOperation.SystemOne => DecisionShape(json!, Alias),
            InferenceOperation.Images => new(Alias, operation, ["text"], false, false, 0, 0, 0,
                image.Items, image.Units, null, null),
            InferenceOperation.Transcription => new(Alias, operation, ["audio"], false, false, 0, 0, 0,
                1, form!.Files[0].Length, null, null),
            InferenceOperation.Speech => new(Alias, operation, ["text"], false, false, 0, 0, 0,
                1, Math.Max(1, String(json!["input"])?.Length ?? 0), null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }

    public HttpContent CreateBody() => json is { } payload
        ? JsonContent.Create(payload, options: WireJson) : CreateForm(Alias);

    private MultipartFormDataContent CreateForm(string model)
    {
        var multipart = new MultipartFormDataContent();
        foreach (var field in form!)
            if (field.Key != "model")
                foreach (var value in field.Value)
                    multipart.Add(new StringContent(value ?? ""), field.Key);
        multipart.Add(new StringContent(model), "model");
        var file = form!.Files[0];
        var content = new StreamContent(file.OpenReadStream());
        if (MediaTypeHeaderValue.TryParse(file.ContentType, out var mediaType))
            content.Headers.ContentType = mediaType;
        multipart.Add(content, "file", Path.GetFileName(file.FileName));
        return multipart;
    }

    private static void RequireMediaScope(HttpContext context, InferenceOperation operation, JsonObject payload)
    {
        if (InferenceAccess.Of(context) is not { KeyId: not null } access)
            return;
        if (operation == InferenceOperation.Chat && payload["messages"] is JsonArray messages)
        {
            foreach (var message in messages.OfType<JsonObject>())
                if (message["content"] is JsonArray parts)
                    foreach (var part in parts.OfType<JsonObject>())
                        Require(String(part["type"]) switch
                        {
                            var kind when IsChatImage(kind) => InferenceScope.ImageInput,
                            "video_url" or "input_video" or "video" => InferenceScope.ImageInput,
                            "input_audio" => InferenceScope.AudioInput,
                            _ => null
                        });
        }
        if (operation == InferenceOperation.SystemOne)
        {
            foreach (var field in new[] { "files", "images" })
                if (payload[field] is JsonArray files)
                    foreach (var file in files)
                        Require(String(file)?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) == true
                            ? InferenceScope.AudioInput : InferenceScope.ImageInput);
        }

        void Require(InferenceScope? scope)
        {
            if (scope.HasValue && !access.Allows(scope.Value))
                throw new ProviderFailure(403, "The inference credential does not allow this media input.");
        }
    }

    public async Task<ProviderExecution> ForwardAsync(Deployment deployment, ProviderAdapter adapter,
        HttpContext context, CancellationToken cancellation)
    {
        // A pre-submission retry replaces the body prepared for the retired instance.
        outbound?.Dispose();
        outbound = null;
        RejectedBeforeInference = false;
        Submitted = false;
        Settled = false;
        if (!deployment.Model.Operations.Contains(operation))
            throw new ProviderFailure(422, "This deployment does not support the requested inference operation.");
        var instance = deployment.Instance ?? throw new ProviderFailure(409, "The selected deployment is not loaded.");
        int? promptTokens = null;
        string? promptCountSource = null;
        string? embeddingEncoding = null;
        var embeddingCount = 0;
        var started = Stopwatch.GetTimestamp();
        if (json?.DeepClone() is JsonObject payload)
        {
            payload["model"] = instance.Id;
            try
            {
                if (!Shape.Fits(deployment.Model.Inputs, deployment.Model.ClientTools, deployment.Model.StructuredOutput))
                    throw new ProviderFailure(422, "This deployment does not support the requested inputs or features.");
                if (!deployment.Yolo)
                {
                    adapter.Prepare(operation, payload);
                    if (operation == InferenceOperation.Embeddings)
                        (promptTokens, promptCountSource, embeddingEncoding, embeddingCount) = PrepareEmbeddings(payload);
                }
            }
            catch (ArgumentException)
            {
                throw new ProviderFailure(400, "The inference body contains invalid or duplicate fields.");
            }
            outbound = JsonContent.Create(payload, options: WireJson);
        }
        else
            outbound = CreateForm(instance.Id);

        await adapter.ConfirmDeploymentAsync(operation, deployment.Model, instance, cancellation);
        var send = Stopwatch.GetTimestamp();
        Submitted = true;
        using var response = await adapter.ExecuteAsync(operation, outbound, cancellation);
        var headers = Stopwatch.GetElapsedTime(send);
        if (!response.IsSuccessStatusCode)
            Settled = true;
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict && adapter.RejectsConflictsBeforeInference &&
            response.Headers.TryGetValues("Mango-Inference-Admission", out var admission) &&
            admission.SequenceEqual(["rejected"]))
        {
            // The generic contract rejects busy/retired instances before admission.
            // A response confirms rejection; a lost connection never reaches here.
            RejectedBeforeInference = true;
            throw new ProviderFailure(409, ProviderAdapter.StateConflict, code: "generic_inference_rejected");
        }
        if (!deployment.Yolo)
            await ProviderAdapter.RequireInferenceSuccessAsync(response, cancellation, operation == InferenceOperation.Chat);
        var eventStream = string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
            StringComparison.OrdinalIgnoreCase);
        if (!deployment.Yolo && operation == InferenceOperation.Chat && json?["stream"] is JsonValue streamFlag &&
            streamFlag.TryGetValue<bool>(out var streaming) && streaming && !eventStream)
            throw new ProviderFailure(502, "The provider did not return an event stream for the streaming chat request.");
        var target = context.Response;
        target.StatusCode = (int)response.StatusCode;
        target.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        target.Headers.CacheControl = "no-store";
        var handle = instance.Id != deployment.Model.NativeId && ProviderIdentity.IsInstanceUuid(instance.Id) ? instance.Id : null;
        var output = new InferenceOutput(context, operation, Alias == handle ? deployment.Model.NativeId : Alias, handle);
        TimeSpan? firstOutput = null;
        var statistics = MeasureOutput(send, response.Content.Headers.ContentType?.MediaType);
        if (embeddingEncoding is not null)
        {
            var bytes = await ProviderAdapter.ReadBoundedAsync(response.Content, ProviderLimits.MaxRequestBytes, cancellation);
            Settled = true;
            CheckEmbeddingResult(bytes, embeddingEncoding, embeddingCount);
            firstOutput = Stopwatch.GetElapsedTime(send);
            statistics.Add(bytes);
            for (var offset = 0; offset < bytes.Length; offset += 16 * 1024)
                await output.WriteAsync(bytes.AsMemory(offset, Math.Min(16 * 1024, bytes.Length - offset)), cancellation);
        }
        else
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            var events = operation == InferenceOperation.Chat && eventStream ? new InferenceEvents(statistics, !deployment.Yolo) : null;
            if (await output.CopyAsync(stream, statistics, events, cancellation) is { } first)
                firstOutput = Stopwatch.GetElapsedTime(send, first);
            Settled = events?.Completed ?? true;
            if (!Settled)
                throw new ProviderFailure(502, "The provider stream ended before reporting completion.");
        }
        await output.CompleteAsync(cancellation);
        statistics.Complete();
        double? inputAudio = null;
        if (operation == InferenceOperation.Transcription)
        {
            try
            {
                using var audio = form!.Files[0].OpenReadStream();
                var header = new byte[4096];
                var read = await audio.ReadAtLeastAsync(header, 44, false, cancellation);
                inputAudio = WavSeconds(header.AsSpan(0, read), form.Files[0].Length);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
        return new(deployment.Id, instance.Fingerprint, operation, deployment.Options.Revision,
            statistics.PromptTokens ?? promptTokens, statistics.PromptTokens is not null ? "provider usage" : promptCountSource,
            headers, firstOutput, Stopwatch.GetElapsedTime(started), Stopwatch.GetElapsedTime(started, send), statistics.FirstToken,
            deployment.Context, statistics.OutputTokens, statistics.Rate, statistics.Bytes, inputAudio ?? statistics.AudioSeconds);
    }

    internal static async Task WriteOutputAsync(HttpContext context, ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        using var progress = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        progress.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await context.Response.Body.WriteAsync(bytes, progress.Token);
            await context.Response.Body.FlushAsync(progress.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            context.Abort();
            throw;
        }
    }

    internal sealed class InferenceEvents(OutputMetrics statistics, bool interpretErrors = true)
    {
        private readonly byte[] line = new byte[16 * 1024];
        private int length;
        private long observed;
        private bool terminalLine;
        public bool Completed { get; private set; }

        public void Read(ReadOnlySpan<byte> bytes)
        {
            observed = Stopwatch.GetTimestamp();
            foreach (var value in bytes)
            {
                if (value == (byte)'\n')
                    FinishLine();
                else if (length < line.Length)
                    line[length++] = value;
            }
        }

        public void FinishStream()
        {
            FinishLine();
            Completed |= terminalLine;
        }

        private void FinishLine()
        {
            var row = line.AsSpan(0, length);
            length = 0;
            if (row.IsEmpty || row.SequenceEqual("\r"u8))
            {
                Completed |= terminalLine;
                terminalLine = false;
                return;
            }
            if (!row.StartsWith("data:"u8))
                return;
            var start = row.Length > 5 && row[5] == (byte)' ' ? 6 : 5;
            var data = row[start..];
            if (!data.IsEmpty && data[^1] == (byte)'\r')
                data = data[..^1];
            terminalLine = data.SequenceEqual("[DONE]"u8);
            if (terminalLine)
                return;
            try
            {
                using var document = JsonDocument.Parse(line.AsMemory(start, data.Length));
                statistics.Observe(document.RootElement, observed);
                var error = document.RootElement.Get("error");
                if (interpretErrors && error.ValueKind != JsonValueKind.Undefined && ProviderAdapter.IsAllocationFailure(error.GetRawText()))
                    throw new ProviderFailure(503, "The provider could not allocate model memory.", allocationFailure: true);
            }
            catch (JsonException) { }
        }
    }

    internal sealed class OutputMetrics(InferenceOperation operation, long sent, string? mediaType, InferenceRequest request)
    {
        private readonly byte[]? sample = mediaType == "application/json" &&
            operation is InferenceOperation.Chat or InferenceOperation.Embeddings or InferenceOperation.SystemOne ? new byte[64 * 1024] :
            operation == InferenceOperation.Speech ? new byte[4096] : null;
        private int length;
        private bool quoted, escaped, overflow;
        private int arrayDepth;
        public long Bytes { get; private set; }
        public int? PromptTokens { get; private set; }
        public int? OutputTokens { get; private set; }
        public TimeSpan? FirstToken { get; private set; }
        public double? Rate { get; private set; }
        public double? AudioSeconds { get; private set; }
        private int? cachedTokens;
        private TimeSpan? lastToken;
        private double? firstTokenMilliseconds;
        private double? bufferedOutputMilliseconds;
        private double? bufferedOutputAge;
        private bool estimatedFirstToken;

        private void Publish(bool estimated = false)
        {
            var previous = request.usage;
            if (previous.PromptTokens == PromptTokens && previous.OutputTokens == OutputTokens &&
                previous.CachedTokens == cachedTokens && previous.TokensPerSecond == Rate &&
                previous.EstimatedRate == estimated && previous.FirstTokenMilliseconds == firstTokenMilliseconds &&
                previous.EstimatedFirstToken == estimatedFirstToken) return;
            request.usage = new(PromptTokens, OutputTokens, cachedTokens, Rate, estimated, firstTokenMilliseconds, estimatedFirstToken);
            request.usageChanged?.Invoke();
        }

        public void Add(ReadOnlySpan<byte> data)
        {
            if (Bytes == 0 && !data.IsEmpty && operation == InferenceOperation.Chat && mediaType == "application/json")
            {
                bufferedOutputMilliseconds = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                bufferedOutputAge = request.requestAge?.Invoke();
            }
            Bytes += data.Length;
            if (sample is null || overflow)
                return;
            if (mediaType == "application/json" && operation != InferenceOperation.Speech)
            {
                // Usage is object metadata. Skip array contents so long choices and embeddings cannot crowd it out.
                foreach (var value in data)
                {
                    var copy = arrayDepth == 0;
                    if (quoted)
                    {
                        if (escaped) escaped = false;
                        else if (value == '\\') escaped = true;
                        else if (value == '"') quoted = false;
                    }
                    else if (value == '"') quoted = true;
                    else if (value == '[') arrayDepth++;
                    else if (value == ']' && arrayDepth > 0) copy = --arrayDepth == 0;
                    if (!copy) continue;
                    if (length == sample.Length) { overflow = true; break; }
                    sample[length++] = value;
                }
                return;
            }
            var copied = Math.Min(data.Length, sample.Length - length);
            data[..copied].CopyTo(sample.AsSpan(length));
            length += copied;
        }

        public void Observe(JsonElement body, long? observed = null)
        {
            (var prompt, OutputTokens, _, Rate, cachedTokens) = BenchmarkProtocol.ReadMetrics(body, (PromptTokens, OutputTokens, null, Rate, cachedTokens));
            // llama.cpp reports freshly evaluated input in prompt_n and reused input separately.
            if (body.Get("usage").Number("prompt_tokens") is >= 0) PromptTokens = prompt;
            else if (body.Get("timings").Number("prompt_n") is int evaluated && evaluated >= 0 && cachedTokens is int cached)
                PromptTokens = (long)evaluated + cached <= int.MaxValue ? evaluated + cached : null;
            if (observed is { } timestamp && body.Get("choices").Items().Any(choice =>
                choice.Get("delta").Text("content") is { Length: > 0 } ||
                choice.Get("delta").Text("reasoning_content") is { Length: > 0 } ||
                choice.Get("delta").Get("tool_calls").Items().Any()))
            {
                lastToken = Stopwatch.GetElapsedTime(sent, timestamp);
                FirstToken ??= lastToken;
                firstTokenMilliseconds ??= request.requestAge?.Invoke();
            }
            else if (observed is null && bufferedOutputMilliseconds is { } elapsed && request.Shape?.Items is null or 1 &&
                OutputTokens is > 0 && body.Get("timings").Get("predicted_ms") is { ValueKind: JsonValueKind.Number } decode &&
                decode.TryGetDouble(out var decodeMilliseconds) && decodeMilliseconds >= 0 && decodeMilliseconds <= elapsed &&
                (decodeMilliseconds > 0 || OutputTokens == 1))
            {
                // Buffered chat exposes the provider's decode span only after generation has finished.
                FirstToken = TimeSpan.FromMilliseconds(elapsed - decodeMilliseconds);
                if (bufferedOutputAge >= decodeMilliseconds)
                {
                    firstTokenMilliseconds = bufferedOutputAge - decodeMilliseconds;
                    estimatedFirstToken = true;
                }
            }
            Publish();
        }

        public void Complete()
        {
            if (sample is not null && mediaType == "application/json" && !overflow && operation != InferenceOperation.Speech)
            {
                try
                {
                    using var document = JsonDocument.Parse(sample.AsMemory(0, length));
                    Observe(document.RootElement);
                }
                catch (JsonException) { }
            }
            else if (sample is not null && operation == InferenceOperation.Speech)
                AudioSeconds = WavSeconds(sample.AsSpan(0, length), Bytes);
            if (Rate is null && OutputTokens is > 1 && FirstToken is { } first && lastToken is { } last &&
                last > first && !BenchmarkProtocol.StreamLooksBuffered(first, last))
            {
                Rate = (OutputTokens - 1) / (last - first).TotalSeconds;
                Publish(estimated: true);
            }
        }
    }

    private static double? WavSeconds(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 12 || !header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WAVE"u8))
            return null;
        uint rate = 0;
        for (var position = 12; position + 8 <= header.Length;)
        {
            var id = header.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(position + 4, 4));
            var start = position + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && start + 16 <= header.Length)
                rate = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(start + 8, 4));
            if (id.SequenceEqual("data"u8))
                return rate == 0 || start + (long)size > length ? null : (double)size / rate;
            var next = start + (long)size + (size & 1);
            if (next > header.Length)
                break;
            position = (int)next;
        }
        return null;
    }

    private static int? OptionalPositive(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<int>(out var result) && result > 0 ? result : null;

    // Extract routing and accounting hints; provider input schema remains opaque.
    private static InferenceShape ChatShape(JsonObject payload, string alias)
    {
        var messages = payload["messages"] as JsonArray;
        var prompt = 256L;
        var media = 0;
        var inputs = new HashSet<string>(StringComparer.Ordinal) { "text" };
        var tools = payload["tools"] is not null && payload["tools"] is not JsonArray { Count: 0 } ||
            payload["tool_choice"] is JsonObject || String(payload["tool_choice"]) == "required";
        foreach (var element in messages ?? [])
        {
            if (element is not JsonObject message) { prompt += Size(element); continue; }
            prompt += 16;
            tools |= message["tool_calls"] is not null || message["function_call"] is not null ||
                String(message["role"]) is "tool" or "function";
            foreach (var field in message.Where(field => field.Key != "content")) prompt += Size(field.Value);
            if (message["content"] is not JsonArray parts) { prompt += Size(message["content"]); continue; }
            foreach (var part in parts)
            {
                var kind = part is JsonObject item ? String(item["type"]) : null;
                if (kind is "video_url")
                {
                    var url = part!["video_url"];
                    var value = String(url is JsonObject videoUrl ? videoUrl["url"] : url);
                    if (value is null || !(value.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase) &&
                        value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 0 ||
                        Uri.TryCreate(value, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https"))
                        throw new ProviderFailure(422, "Use video_url with inline base64 video or an HTTP(S) video URL supported by the destination.");
                    inputs.Add("video");
                    media++;
                }
                else if (kind is "input_video" or "video" || part is JsonObject video &&
                    (video.ContainsKey("video_url") || video.ContainsKey("input_video")))
                    throw new ProviderFailure(422, "Use video_url with a video source supported by the destination.");
                else if (IsChatImage(kind))
                {
                    if (kind == "image")
                    {
                        if (part!["source"] is not JsonObject source || String(source["type"]) != "base64" ||
                            (source["media_type"] is { } type && String(type)?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) ||
                            String(source["data"]) is not { Length: > 0 })
                            throw new ProviderFailure(422, "Use inline base64 media supported by the selected deployment.");
                    }
                    else
                    {
                        var url = part!["image_url"];
                        RequireInlineMedia(String(url is JsonObject image ? image["url"] : url), "image");
                    }
                    inputs.Add("image");
                    media++;
                }
                else if (kind is "input_audio") { inputs.Add("audio"); media++; }
                else prompt += part is JsonObject text && String(text["type"]) == "text" ? Size(text["text"]) + 8 : Size(part);
            }
        }
        return new(alias, InferenceOperation.Chat, inputs.ToArray(), tools,
            payload["response_format"] is JsonObject format && String(format["type"]) != "text",
            prompt + Size(payload["tools"]) + Size(payload["response_format"]),
            OptionalPositive(payload["max_completion_tokens"]) ?? OptionalPositive(payload["max_tokens"]) ?? 0,
            media, OptionalPositive(payload["n"]) ?? 1, 1, null, null, CanCountPrompt: media == 0);
    }

    private static (int, string, string?, int) PrepareEmbeddings(JsonObject payload)
    {
        var encoding = String(payload["encoding_format"]) ?? "float";
        var rows = EmbeddingRows(payload);
        var largest = rows.Max(row => (int)Math.Min(int.MaxValue, Size(row) + 32));
        return (largest, "routing estimate",
            encoding is "float" or "base64" ? encoding : null, rows.Length);
    }

    private static JsonNode[] EmbeddingRows(JsonObject payload)
    {
        var input = payload["input"] ?? JsonValue.Create("")!;
        if (String(input) is not null || input is JsonArray { Count: > 0 } tokens && tokens.All(IsToken))
            return [input];
        if (input is JsonArray { Count: > 0 } batch)
            return batch.Select(item => item ?? JsonValue.Create("")!).ToArray();
        return [input];
    }

    private static void CheckEmbeddingResult(byte[] bytes, string encoding, int count)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var data = document.RootElement.Get("data");
            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != count)
                throw new ProviderFailure(502, "The provider returned an unexpected embedding batch shape.");
            var indexes = new HashSet<int>();
            int? vectorLength = null;
            foreach (var row in data.Items())
            {
                var index = row.Get("index");
                if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var value) ||
                    value < 0 || value >= count || !indexes.Add(value))
                    throw new ProviderFailure(502, "The provider returned invalid embedding indexes.");
                var embedding = row.Get("embedding");
                var length = EmbeddingLength(embedding, encoding);
                if (length == 0 || vectorLength is { } first && length != first)
                    throw new ProviderFailure(502, "The provider returned invalid or inconsistent embedding vectors.");
                vectorLength = length;
            }
        }
        catch (JsonException)
        {
            throw new ProviderFailure(502, "The provider returned invalid embedding data.");
        }
    }

    private static int EmbeddingLength(JsonElement embedding, string encoding)
    {
        if (encoding == "float")
            return embedding.ValueKind == JsonValueKind.Array &&
                embedding.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Number)
                ? embedding.GetArrayLength() : 0;
        return embedding.ValueKind == JsonValueKind.String &&
            Base64.IsValid(embedding.GetString(), out var bytes) && bytes % sizeof(float) == 0
            ? bytes / sizeof(float) : 0;
    }

    private static void CheckImage(JsonObject payload)
    {
        if (String(payload["prompt"]) is not { Length: > 0 })
            throw new ProviderFailure(400, "Image generation requires a text prompt.");
        if (payload["response_format"] is { } format && String(format) != "b64_json")
            throw new ProviderFailure(422, "Mango supports synchronous inline image results.");
        if (payload["stream"] is { } stream && (stream is not JsonValue flag || !flag.TryGetValue<bool>(out var streaming) || streaming))
            throw new ProviderFailure(422, "The image generation contract returns one synchronous result.");
        payload["response_format"] ??= "b64_json";
        if (payload["n"] is { } count && Positive(count, "n") > 8)
            throw new ProviderFailure(400, "An image request can generate up to eight images.");
        var width = payload["width"] is { } w ? Positive(w, "width") : 0;
        var height = payload["height"] is { } h ? Positive(h, "height") : 0;
        if (String(payload["size"]) is { } size && size != "auto")
        {
            var parts = size.Split('x');
            if (parts.Length != 2 || !int.TryParse(parts[0], out width) || !int.TryParse(parts[1], out height) ||
                width < 1 || height < 1 || payload["width"] is not null || payload["height"] is not null)
                throw new ProviderFailure(400, "Specify one valid image size.");
        }
        if (width > 4096 || height > 4096 || (long)width * height > MaxImagePixels)
            throw new ProviderFailure(422, "The image size exceeds the supported bounds.");
    }

    private static void CheckSpeech(JsonObject payload)
    {
        if (String(payload["input"]) is not { Length: > 0 and <= MaxSpeechCharacters })
            throw new ProviderFailure(400, "Speech input must contain between 1 and 4096 characters.");
        if (payload["voice"] is not null &&
            (String(payload["voice"]) is not { Length: > 0 and <= 128 } voice ||
            voice.Any(character => !char.IsLetterOrDigit(character) && character is not (' ' or '.' or '_' or '-'))))
            throw new ProviderFailure(400, "Choose a provider voice name.");
    }

    private static InferenceShape DecisionShape(JsonObject payload, string alias)
    {
        var media = 0;
        var inputs = new HashSet<string>(StringComparer.Ordinal) { "text" };
        foreach (var key in new[] { "files", "images" })
            if (payload[key] is JsonArray files)
                foreach (var file in files)
                {
                    inputs.Add(String(file)?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) == true ? "audio" : "image");
                    media++;
                }
        return new(alias, InferenceOperation.SystemOne, inputs.ToArray(), false, false,
            Size(payload["state"]) + Size(payload["questions"]) + 128, 128, media, 1, 1, null, null);
    }
    private static void RequireInlineMedia(string? value, string modality)
    {
        if (value?.StartsWith($"data:{modality}/", StringComparison.OrdinalIgnoreCase) != true ||
            value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is < 1 or > 80)
            throw new ProviderFailure(422, "Use inline base64 media supported by the selected deployment.");
    }

    private static long Size(JsonNode? node) => node is null ? 0
        : Encoding.UTF8.GetByteCount(String(node) ?? node.ToJsonString());

    private static int Positive(JsonNode node, string name) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) && number > 0 ? number
            : throw new ProviderFailure(400, $"Enter a positive integer for {name}.");

    private static bool IsToken(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) && number >= 0;

    private static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string RequireIdentifier(string? value) => ProviderIdentity.PublicIdentifier(value) ? value!
        : throw new ProviderFailure(400, "Specify a model identifier or a user-set alias.");

    private static void RequireFields(JsonObject payload, string[] allowed)
    {
        if (payload.Any(field => !allowed.Contains(field.Key, StringComparer.Ordinal)))
            throw new ProviderFailure(400, "The inference request contains an unsupported field.");
    }

    public void Dispose() => outbound?.Dispose();
}
