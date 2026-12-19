using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Providers;

// An already-compiled Chat payload, not a model/settings/context configuration object.
public sealed class OpenAiChatRequest
{
    private readonly string? bearerToken;
    private readonly ImmutableDictionary<string, string> headers;
    public Uri Endpoint { get; }
    public JsonElement Payload { get; }
    public ProviderProtocol Protocol { get; }
    public bool ResponsesApi => Protocol == ProviderProtocol.OpenAiResponses;
    public bool RetryRateLimit { get; init; } = true;

    public OpenAiChatRequest(Uri endpoint, JsonElement compiledBody, string? bearerToken = null,
        IReadOnlyDictionary<string, string>? headers = null, bool responsesApi = false, ProviderProtocol? protocol = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Require(endpoint.IsAbsoluteUri && endpoint.Scheme is "http" or "https" &&
            endpoint.UserInfo.Length == 0 && endpoint.Fragment.Length == 0, "endpoint must be an absolute HTTP URL without user info or fragment");
        if (bearerToken is not null)
            Require(!string.IsNullOrWhiteSpace(bearerToken) && !bearerToken.Any(char.IsWhiteSpace), "invalid bearer credential");
        Protocol = protocol ?? (responsesApi ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat);
        Require(Enum.IsDefined(Protocol), "invalid protocol");
        if (Protocol is not ProviderProtocol.OpenAiChat)
        {
            Require(compiledBody.ValueKind == JsonValueKind.Object, "body must be an object");
            UniqueProperties(compiledBody);
            _ = String(compiledBody, "model");
            Require(compiledBody.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True, "stream must be true");
            if (ResponsesApi) OpenAiResponsesRequest.Validate(compiledBody);
            else if (Protocol == ProviderProtocol.Gemini) GeminiRequest.Validate(compiledBody);
            else if (Protocol == ProviderProtocol.Ollama) OllamaRequest.Validate(compiledBody);
            else AnthropicRequest.Validate(compiledBody);
        }
        else Validate(compiledBody);
        this.headers = (headers ?? ImmutableDictionary<string, string>.Empty)
            .ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        using var validation = new HttpRequestMessage();
        foreach (var pair in this.headers)
        {
            Require(!(Protocol is ProviderProtocol.Anthropic or ProviderProtocol.Gemini ?
                pair.Key.Equals(Protocol == ProviderProtocol.Anthropic ? "x-api-key" : "x-goog-api-key", StringComparison.OrdinalIgnoreCase) :
                pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) || bearerToken is null,
                "authentication must have one owner");
            if (Protocol is ProviderProtocol.Anthropic or ProviderProtocol.Gemini)
                Require(bearerToken is null || !pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase), "authentication must have one owner");
            Require(!pair.Value.Contains('\r') && !pair.Value.Contains('\n'), "invalid header value");
            try { validation.Headers.Add(pair.Key, pair.Value); }
            catch (Exception error) when (error is FormatException or InvalidOperationException or ArgumentException)
            {
                throw new ArgumentException("Invalid Chat request header.");
            }
        }
        Endpoint = endpoint;
        Payload = compiledBody.Clone();
        this.bearerToken = bearerToken;
    }

    // Every invocation owns a fresh message/content; disposing it never affects this frozen request.
    public HttpRequestMessage CreateHttpRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        try
        {
            string wireBody = Payload.GetRawText();
            if (Protocol == ProviderProtocol.Gemini)
            {
                var geminiBody = System.Text.Json.Nodes.JsonNode.Parse(wireBody)!.AsObject();
                geminiBody.Remove("model");
                geminiBody.Remove("stream");
                wireBody = geminiBody.ToJsonString();
            }
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(wireBody));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            if (!headers.ContainsKey("Accept")) request.Headers.Accept.Add(new(Protocol == ProviderProtocol.Ollama ? "application/x-ndjson" : "text/event-stream"));
            if (Protocol == ProviderProtocol.Anthropic)
            {
                if (bearerToken is not null) request.Headers.Add("x-api-key", bearerToken);
                if (!headers.ContainsKey("anthropic-version")) request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else if (Protocol == ProviderProtocol.Gemini)
            {
                if (bearerToken is not null) request.Headers.Add("x-goog-api-key", bearerToken);
            }
            else if (bearerToken is not null) request.Headers.Authorization = new("Bearer", bearerToken);
            foreach (var pair in headers) request.Headers.Add(pair.Key, pair.Value);
            return request;
        }
        catch { request.Dispose(); throw; }
    }

    public bool HasDeepSeekSearch => Protocol == ProviderProtocol.OpenAiChat &&
        Payload.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array &&
        tools.EnumerateArray().Any(t => t.GetProperty("type").GetString() == "deepseek_web_search");

    private static void Validate(JsonElement root)
    {
        Require(root.ValueKind == JsonValueKind.Object, "body must be an object");
        UniqueProperties(root);
        _ = String(root, "model");
        Require(root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True, "stream must be true");
        if (root.TryGetProperty("n", out var count))
            Require(count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n == 1, "only one choice is supported by this transport");
        Require(root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array &&
            messages.GetArrayLength() > 0, "messages must be a nonempty array");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages.EnumerateArray())
        {
            Require(message.ValueKind == JsonValueKind.Object, "message must be an object");
            var role = String(message, "role");
            Require(role is "system" or "developer" or "user" or "assistant" or "tool", "invalid message role");
            Require(pending.Count == 0 || role == "tool", "tool calls must be paired before the next message");
            var hasContent = message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null;
            if (hasContent)
            {
                Require(content.ValueKind is JsonValueKind.String or JsonValueKind.Array, "invalid message content");
                if (content.ValueKind == JsonValueKind.Array)
                    foreach (var part in content.EnumerateArray())
                    {
                        Require(part.ValueKind == JsonValueKind.Object, "content part must be an object");
                        _ = String(part, "type");
                    }
            }
            var hasCalls = message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind != JsonValueKind.Null;
            Require(!hasCalls || role == "assistant", "only assistant messages may contain tool calls");
            if (hasCalls)
            {
                Require(calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0, "tool calls must be a nonempty array");
                foreach (var call in calls.EnumerateArray())
                {
                    Require(call.ValueKind == JsonValueKind.Object && String(call, "type") == "function", "invalid tool call");
                    var id = String(call, "id");
                    Require(SafeId(id) && seen.Add(id), "invalid or duplicate tool call identity");
                    var function = Object(call, "function");
                    Require(SafeName(String(function, "name")), "invalid tool name");
                    var arguments = String(function, "arguments");
                    try
                    {
                        using var parsed = JsonDocument.Parse(arguments);
                        Require(parsed.RootElement.ValueKind == JsonValueKind.Object, "tool arguments must be an object");
                        UniqueProperties(parsed.RootElement);
                    }
                    catch (JsonException) { throw new ArgumentException("Invalid compiled Chat request: malformed tool arguments."); }
                    pending.Add(id);
                }
            }
            if (role == "tool")
                Require(pending.Remove(String(message, "tool_call_id")), "tool result has no pending call");
            else Require(!message.TryGetProperty("tool_call_id", out _), "tool result identity requires tool role");
            Require(hasContent || role == "assistant" && (hasCalls ||
                message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String), "message content is missing");
        }
        Require(pending.Count == 0, "unpaired tool call history");
        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind == JsonValueKind.Null) return;
        Require(tools.ValueKind == JsonValueKind.Array, "tools must be an array");
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool search = false;
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind == JsonValueKind.Object && String(tool, "type") == "deepseek_web_search")
            {
                Require(!search && tool.EnumerateObject().Count() == 1 && String(root, "model") == "deepseek-flash" &&
                    (tools.GetArrayLength() == 1 || root.TryGetProperty("thinking", out var thinking) &&
                        thinking.ValueKind == JsonValueKind.Object && String(thinking, "type") == "enabled"),
                    "DeepSeek web search requires deepseek-flash and thinking when combined with functions");
                search = true;
                continue;
            }
            Require(tool.ValueKind == JsonValueKind.Object && String(tool, "type") == "function", "invalid tool definition");
            var function = Object(tool, "function");
            var name = String(function, "name");
            Require(SafeName(name) && names.Add(name), "invalid or duplicate tool definition name");
            if (function.TryGetProperty("parameters", out var parameters))
                Require(parameters.ValueKind == JsonValueKind.Object, "parameters must be a JSON schema object");
        }
    }

    private static void UniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                Require(names.Add(property.Name), "duplicate JSON property");
                UniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) UniqueProperties(item);
    }

    private static string String(JsonElement value, string name)
    {
        Require(value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(field.GetString()), $"missing or invalid {name}");
        return field.GetString()!;
    }

    private static JsonElement Object(JsonElement value, string name)
    {
        Require(value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Object, $"missing or invalid {name}");
        return field;
    }

    private static bool SafeName(string value) => Regex.IsMatch(value, "\\A[A-Za-z0-9_-]{1,64}\\z");
    private static bool SafeId(string value) => Regex.IsMatch(value, "\\A[A-Za-z0-9_-]{1,128}\\z");
    private static void Require(bool valid, string reason)
    {
        if (!valid) throw new ArgumentException($"Invalid compiled Chat request: {reason}.");
    }
}
