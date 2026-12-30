using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

public sealed class GeminiStream(bool requiresCallSignature = false) : IProviderStreamDecoder
{
    private readonly List<ProviderToolCall> calls = [];
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private string? finishReason;
    private bool pendingCode;
    private JsonElement pendingCodePart;
    public bool IsClosed { get; private set; }
    public bool HasSemanticTerminal => finishReason is not null;

    public IReadOnlyList<ProviderStreamEvent> Accept(string payload)
    {
        if (IsClosed) return [];
        if (payload.Trim() == "[DONE]") return Complete();
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return Fail(ProviderHttpError.Parse(200, payload) with { HttpStatus = null });
            var events = new List<ProviderStreamEvent> { new ProviderStreamEvent.Metadata(root) };
            if (root.TryGetProperty("promptFeedback", out var feedback) && feedback.TryGetProperty("blockReason", out _))
                return Fail(new(ProviderFailureKind.Api, "The Gemini request was blocked."));
            if (root.TryGetProperty("candidates", out var candidates))
            {
                Require(candidates.GetArrayLength() <= 1);
                foreach (var candidate in candidates.EnumerateArray())
                {
                    if (candidate.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out var text))
                            {
                                Require(!HasSemanticTerminal);
                                var value = text.GetString() ?? "";
                                bool thought = part.TryGetProperty("thought", out var flag) && flag.ValueKind == JsonValueKind.True;
                                if (value.Length > 0) events.Add(thought ? new ProviderStreamEvent.ThoughtDelta(value) : new ProviderStreamEvent.TextDelta(value));
                                events.Add(new ProviderStreamEvent.ProtocolItem(part));
                            }
                            if (part.TryGetProperty("functionCall", out var function))
                            {
                                Require(!HasSemanticTerminal && calls.Count < 1024);
                                var name = function.GetProperty("name").GetString()!;
                                var id = function.TryGetProperty("id", out var wireId) && !string.IsNullOrWhiteSpace(wireId.GetString())
                                    ? wireId.GetString()! : "gemini_call_" + Guid.NewGuid().ToString("N");
                                Require(!requiresCallSignature || function.TryGetProperty("id", out var requiredId) && !string.IsNullOrWhiteSpace(requiredId.GetString()));
                                Require(ids.Add(id));
                                var args = function.TryGetProperty("args", out var arguments) ? arguments : JsonSerializer.SerializeToElement(new { });
                                Require(args.ValueKind == JsonValueKind.Object && args.GetRawText().Length <= 1_048_576 &&
                                    System.Text.RegularExpressions.Regex.IsMatch(name, "\\A[A-Za-z0-9_-]{1,64}\\z") &&
                                    System.Text.RegularExpressions.Regex.IsMatch(id, "\\A[A-Za-z0-9_-]{1,128}\\z"));
                                var normalized = JsonNode.Parse(part.GetRawText())!.AsObject();
                                normalized["functionCall"]!["id"] = id;
                                if (!normalized.ContainsKey("thoughtSignature") && function.TryGetProperty("thought_signature", out var signature))
                                    normalized["thoughtSignature"] = signature.GetString();
                                if (requiresCallSignature) Require(normalized["thoughtSignature"] is JsonValue signed &&
                                    signed.TryGetValue<string>(out var signatureText) && !string.IsNullOrWhiteSpace(signatureText));
                                normalized["functionCall"]!.AsObject().Remove("thought_signature");
                                var call = new ProviderToolCall("gemini_" + calls.Count, id, name, args.GetRawText(), JsonSerializer.SerializeToElement(normalized));
                                calls.Add(call);
                                events.Add(new ProviderStreamEvent.ToolCallUpdate(call));
                                events.Add(new ProviderStreamEvent.ProtocolItem(JsonSerializer.SerializeToElement(normalized)));
                            }
                            if (part.TryGetProperty("executableCode", out var code))
                            {
                                Require(!pendingCode);
                                pendingCode = true;
                                pendingCodePart = code.Clone();
                                events.Add(new ProviderStreamEvent.ProtocolItem(part));
                                events.Add(new ProviderStreamEvent.HostedTool(JsonSerializer.SerializeToElement(new { id = "gemini_code", status = "in_progress", code })));
                            }
                            if (part.TryGetProperty("codeExecutionResult", out var result))
                            {
                                Require(pendingCode);
                                pendingCode = false;
                                events.Add(new ProviderStreamEvent.ProtocolItem(part));
                                events.Add(new ProviderStreamEvent.HostedTool(JsonSerializer.SerializeToElement(new { id = "gemini_code", status = "completed", code = pendingCodePart, result })));
                            }
                        }
                    if (candidate.TryGetProperty("groundingMetadata", out var grounding))
                        events.Add(new ProviderStreamEvent.HostedTool(JsonSerializer.SerializeToElement(new { id = "gemini_search", status = "completed", grounding })));
                    if (candidate.TryGetProperty("finishReason", out var reason) && !string.IsNullOrWhiteSpace(reason.GetString()))
                        finishReason = reason.GetString();
                }
            }
            if (root.TryGetProperty("usageMetadata", out var usage))
            {
                long Count(string name) => usage.TryGetProperty(name, out var value) && value.TryGetInt64(out var n) && n >= 0 ? n : 0;
                events.Add(new ProviderStreamEvent.Usage(JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["prompt_tokens"] = Count("promptTokenCount"), ["completion_tokens"] = Count("candidatesTokenCount") + Count("thoughtsTokenCount"),
                    ["total_tokens"] = Count("totalTokenCount"), ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = Count("cachedContentTokenCount") },
                    ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = Count("thoughtsTokenCount") }
                })));
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { return Fail(new(ProviderFailureKind.Protocol, "The server response could not be read.")); }
    }
    public IReadOnlyList<ProviderStreamEvent> Complete()
    {
        if (IsClosed) return [];
        if (!HasSemanticTerminal || pendingCode) return Fail(new(ProviderFailureKind.Protocol, "The Gemini stream ended before semantic completion.", RetryableTransport: true));
        if (finishReason != "STOP") return Fail(new(ProviderFailureKind.Api, "The Gemini output did not complete: " + finishReason));
        IsClosed = true;
        var events = new List<ProviderStreamEvent>();
        if (calls.Count > 0) events.Add(new ProviderStreamEvent.ToolCallsReady(calls.ToImmutableArray()));
        events.Add(new ProviderStreamEvent.Completed(finishReason));
        return events;
    }
    public IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure)
    {
        if (IsClosed) return [];
        IsClosed = true;
        return [new ProviderStreamEvent.Failed(failure)];
    }
    private static void Require(bool valid) { if (!valid) throw new JsonException("Invalid Gemini stream."); }
}
