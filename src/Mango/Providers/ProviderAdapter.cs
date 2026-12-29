using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mango.Host;

namespace Mango.Providers;

internal abstract class ProviderAdapter(HttpClient http, ProviderEndpoint endpoint)
{
    internal const string StateConflict = "The provider is busy or its model state has changed.";
    internal const string TemporarilyUnavailable = "The provider is temporarily unavailable.";
    internal const string ContextLimitExceeded = "The provider rejected the request because it exceeds its context limit.";
    protected ProviderEndpoint Endpoint { get; } = endpoint;
    protected virtual Uri RequestAddress => new(Endpoint.Address);
    protected bool Managed => Endpoint.Mode == ProviderMode.Managed;
    public virtual int? OwnedProcessId => null;
    protected virtual string? Bearer => Endpoint.ProtectedToken is { } token ? ProviderSecrets.Open(token) : null;
    public abstract Task<ProviderInventory> InspectAsync(CancellationToken cancellation);

    public virtual Task LoadAsync(ProviderModel model, int? context, CancellationToken cancellation) =>
        Task.FromException(new ProviderFailure(409, "This endpoint has no authorized load operation."));
    public virtual Task UnloadAsync(ProviderModel model, CancellationToken cancellation) =>
        Task.FromException(new ProviderFailure(409, "This endpoint has no authorized unload operation."));
    public virtual Task StopAsync(CancellationToken cancellation) =>
        Task.FromException(new ProviderFailure(409, "Mango does not own this provider process."));

    public virtual Task<int?> CountChatAsync(JsonObject payload, CancellationToken cancellation) => Task.FromResult<int?>(null);
    public virtual Task<int?> CountEmbeddingAsync(JsonNode input, string nativeId, CancellationToken cancellation) =>
        Task.FromResult<int?>(null);
    public virtual Task<bool?> CheckIdleAsync(ProviderModel model, CancellationToken cancellation) => Task.FromResult<bool?>(null);
    public virtual Task ConfirmDeploymentAsync(InferenceOperation operation, ProviderModel model, ProviderInstance instance,
        CancellationToken cancellation) => Task.CompletedTask;
    public virtual void Prepare(InferenceOperation operation, JsonObject payload) { }
    // llama.cpp-compatible runtimes expose the standard effort control through template capabilities.
    protected static string[]? ReportedEfforts(JsonElement row, JsonElement properties = default)
    {
        var levels = row.Get("capabilities").Get("reasoning").Get("allowed_options").Strings()
            .Concat(row.Get("reasoning_efforts").Strings()).Where(ProviderIdentity.ValidEffort).Distinct().Take(32).ToArray();
        if (levels.Length > 0) return levels;
        return properties.Get("chat_template_caps").IsTrue("supports_reasoning_effort") ? ["low", "medium", "high"] : null;
    }

    public virtual bool TransparentInference => false;
    public virtual bool RejectsConflictsBeforeInference => false;
    public virtual bool ValidatesChatContext => false;
    protected virtual string InferenceQuery => "";

    public Task<HttpResponseMessage> ExecuteAsync(InferenceOperation operation, HttpContent content, CancellationToken cancellation) =>
        SendAsync(HttpMethod.Post, InferencePaths.Path(operation) + InferenceQuery, content, cancellation);

    protected async Task<JsonElement> JsonAsync(string path, CancellationToken cancellation,
        object? body = null, bool optional = false, bool lifecycle = false, bool lmStudioLoad = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(lifecycle ? ProviderLimits.LifecycleTimeout : ProviderLimits.ControlTimeout);
        try
        {
            using var response = await SendAsync(body is null ? HttpMethod.Get : HttpMethod.Post, path,
                body is null ? null : JsonContent.Create(body), timeout.Token);
            if (optional && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or
                HttpStatusCode.NotImplemented or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return default;
            await RequireInferenceSuccessAsync(response, timeout.Token, lmStudioLoad: lmStudioLoad);
            var bytes = await ReadBoundedAsync(response.Content, ProviderLimits.MaxControlBytes, timeout.Token);
            if (bytes.Length == 0 && lifecycle)
                return default;
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ProviderFailure(504, "The provider did not respond in time.");
        }
        catch (JsonException)
        {
            throw new ProviderFailure(502, "The provider returned invalid inventory or control data.");
        }
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellation)
    {
        if (content.Headers.ContentLength > limit)
            throw new ProviderFailure(502, "The provider response exceeded the supported size.");
        await using var stream = await content.ReadAsStreamAsync(cancellation);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellation)) != 0)
        {
            if (result.Length + count > limit)
                throw new ProviderFailure(502, "The provider response exceeded the supported size.");
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    protected async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, new Uri(RequestAddress, path)) { Content = content };
        if (Bearer is { } bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        }
        catch (HttpRequestException error)
        {
            throw new ProviderFailure(502, "Mango could not reach the configured provider.",
                connectionRefused: error.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused });
        }
    }

    public static void RequireSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;
        var status = (int)response.StatusCode;
        throw new ProviderFailure(status switch
        {
            400 or 409 or 413 or 422 or 429 or 503 or 504 => status,
            _ => 502
        }, status switch
        {
            401 or 403 => "The provider refused its configured credential or management permission.",
            404 or 405 or 501 => "The provider does not expose this operation for the selected deployment.",
            400 or 422 => "The provider rejected the request parameters or input limits.",
            409 => StateConflict,
            429 or 503 => TemporarilyUnavailable,
            _ => $"The provider returned HTTP {status}."
        });
    }

    internal static async Task RequireInferenceSuccessAsync(HttpResponseMessage response, CancellationToken cancellation,
        bool chat = false, bool lmStudioLoad = false)
    {
        if (response.IsSuccessStatusCode)
            return;
        if ((int)response.StatusCode == 507)
            throw new ProviderFailure(503, "The provider could not allocate model memory.", allocationFailure: true);
        if ((int)response.StatusCode is 400 or 409 or 422 or >= 500)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var buffer = new byte[4096];
            var read = 0;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                while (read < buffer.Length)
                {
                    var chunk = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);
                    if (chunk == 0)
                        break;
                    read += chunk;
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            var message = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            if (lmStudioLoad && IsLmStudioLoadFailure(message))
                throw new ProviderFailure(409, IsAllocationFailure(message) ||
                    message.Contains("insufficient system resources", StringComparison.OrdinalIgnoreCase)
                    ? "LM Studio refused the model load because it reported insufficient memory."
                    : "LM Studio reported that the model load failed.", code: "load_rejected");
            if (IsAllocationFailure(message))
                throw new ProviderFailure(503, "The provider could not allocate model memory.", allocationFailure: true);
            if (chat && (int)response.StatusCode is 400 or 422 && IsContextFailure(message))
                throw new ProviderFailure(422, ContextLimitExceeded);
        }
        RequireSuccess(response);
    }

    private static bool IsLmStudioLoadFailure(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.Get("error").Text("type") == "model_load_failed";
        }
        catch (JsonException) { return false; }
    }

    private static bool IsContextFailure(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.Get("error");
            var message = error.Text("message");
            return error.Text("code") == "context_length_exceeded" ||
                message?.StartsWith("prompt is too long:", StringComparison.OrdinalIgnoreCase) == true ||
                message?.StartsWith("input length and `max_tokens` exceed context limit:", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool IsAllocationFailure(string message) =>
        message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("out_of_memory", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("allocation failed", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("cannot allocate memory", StringComparison.OrdinalIgnoreCase);

    protected ProviderModel Model(string nativeId, string displayName, string? variant, string[] inputs, string[] outputs,
        InferenceOperation[] operations, ProviderInstance[] instances, int? theoreticalContext, bool tools = false,
        bool structured = false, int? dimensions = null, string[]? encodings = null, long? artifactBytes = null,
        string? managementId = null, bool installed = true, bool supportsLoad = true, bool supportsUnload = true,
        string? format = null, int? mediaTokensPerItem = null) =>
        new(ProviderIdentity.Model(Endpoint.Id, nativeId), nativeId, managementId ?? nativeId, displayName,
            variant, inputs, outputs, operations, instances, theoreticalContext, tools, structured,
            dimensions, encodings ?? [], artifactBytes, installed, supportsLoad, supportsUnload, format,
            ReportedMediaTokensPerItem: mediaTokensPerItem);

}

internal static class ProviderJson
{
    public static JsonElement Get(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    public static string? Text(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.String } element ? element.GetString() : null;
    public static int? Number(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Number } element && element.TryGetInt32(out var number) && number > 0
            ? number : null;
    public static long? Long(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Number } element && element.TryGetInt64(out var number) && number > 0
            ? number : null;
    public static bool IsTrue(this JsonElement value, string name) => value.Get(name).ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();
    public static string[] Strings(this JsonElement value) => value.Items()
        .Where(item => item.ValueKind == JsonValueKind.String)
        .Select(item => item.GetString()!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}

internal static class ProviderSecrets
{
    private const string LinuxPrefix = "linux:";
    private const string MacPrefix = "macos:";

    // Unix provider credentials are kept in the owner-only snapshot and data directory.
    public static string Protect(string secret) => OperatingSystem.IsMacOS() ? MacPrefix + secret :
        OperatingSystem.IsLinux() ? LinuxPrefix + secret : Host.WindowsSecrets.Protect(secret);

    public static string Open(string protectedToken)
    {
        try
        {
            if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return Host.WindowsSecrets.Open(protectedToken);
            var prefix = OperatingSystem.IsMacOS() ? MacPrefix : LinuxPrefix;
            if (protectedToken.StartsWith(prefix, StringComparison.Ordinal) && protectedToken.Length > prefix.Length)
                return protectedToken[prefix.Length..];
            throw new FormatException();
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or FormatException)
        {
            throw new ProviderFailure(502, "The provider credential cannot be read by this Mango service. Enter it again locally.");
        }
    }
}

internal static class InferencePaths
{
    public static string Path(InferenceOperation operation) => operation switch
    {
        InferenceOperation.Chat => "/v1/chat/completions",
        InferenceOperation.Embeddings => "/v1/embeddings",
        InferenceOperation.Images => "/v1/images/generations",
        InferenceOperation.Transcription => "/v1/audio/transcriptions",
        InferenceOperation.Speech => "/v1/audio/speech",
        InferenceOperation.SystemOne => "/v1/systemone",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}
