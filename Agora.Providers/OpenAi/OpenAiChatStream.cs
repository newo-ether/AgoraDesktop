using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Providers;

// One Chat request's protocol state. Transport EOF is never a semantic terminal marker.
public sealed class OpenAiChatStream(bool deepSeekSearch = false) : IProviderStreamDecoder
{
    private readonly DeepSeekSearchStream? search = deepSeekSearch ? new() : null;
    private readonly Dictionary<int, PendingCall> calls = [];
    private string? finishReason;
    private bool producedOutput;
    private bool closed;
    public bool HasSemanticTerminal => finishReason is not null || SawDone;
    public bool SawDone { get; private set; }
    public bool IsClosed => closed;

    public IReadOnlyList<ProviderStreamEvent> Accept(string payload)
    {
        if (closed) return [];
        if (payload.Trim() == "[DONE]")
        {
            SawDone = true;
            return Complete();
        }
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Require(root.ValueKind == JsonValueKind.Object);
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return Fail(ProviderHttpError.Parse(200, payload) with { HttpStatus = null });
            if (Text(root, "outcome")?.Equals("failed_to_generate", StringComparison.OrdinalIgnoreCase) == true)
                return Fail(new(ProviderFailureKind.Api, "failed_to_generate"));
            var events = new List<ProviderStreamEvent> { new ProviderStreamEvent.Metadata(root) };
            if (root.TryGetProperty("choices", out var choices))
            {
                Require(choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() <= 1);
                if (choices.GetArrayLength() == 1)
                {
                    var choice = choices[0];
                    Require(choice.ValueKind == JsonValueKind.Object);
                    if (choice.TryGetProperty("index", out var index)) Require(index.GetInt32() == 0);
                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind != JsonValueKind.Null)
                    {
                        Require(delta.ValueKind == JsonValueKind.Object);
                        var hasDelta = false;
                        var reasoning = Text(delta, "reasoning_content") is { Length: > 0 } native
                            ? native : Text(delta, "reasoning");
                        if (delta.TryGetProperty("reasoning_details", out var details) && details.ValueKind != JsonValueKind.Null)
                        {
                            Require(details.ValueKind == JsonValueKind.Array);
                            var parts = details.EnumerateArray().Where(d => Text(d, "type") is "reasoning.text" or "text")
                                .Select(d => Text(d, "text")).Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
                            if (parts.Length > 0) reasoning = string.Concat(parts);
                        }
                        if (!string.IsNullOrEmpty(reasoning))
                        {
                            events.Add(new ProviderStreamEvent.ThoughtDelta(reasoning));
                            producedOutput |= !string.IsNullOrWhiteSpace(reasoning);
                            hasDelta = true;
                        }
                        if (Text(delta, "content") is { Length: > 0 } content)
                        {
                            events.Add(new ProviderStreamEvent.TextDelta(content));
                            producedOutput |= !string.IsNullOrWhiteSpace(content);
                            hasDelta = true;
                        }
                        if (delta.TryGetProperty("tool_calls", out var tools) && tools.ValueKind != JsonValueKind.Null)
                        {
                            Require(tools.ValueKind == JsonValueKind.Array);
                            foreach (var tool in tools.EnumerateArray())
                            {
                                Require(finishReason is null);
                                events.Add(new ProviderStreamEvent.ToolCallUpdate(UpdateCall(tool)));
                                hasDelta = true;
                            }
                        }
                        Require(finishReason is null || !hasDelta);
                    }
                    if (search != null) producedOutput |= search.Accept(choice, events);
                    if (Text(choice, "finish_reason") is { } reason && !string.IsNullOrWhiteSpace(reason))
                    {
                        reason = reason.ToLowerInvariant();
                        Require(finishReason is null || finishReason == reason);
                        finishReason = reason;
                    }
                }
            }
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null)
            {
                Require(usage.ValueKind == JsonValueKind.Object);
                events.Add(new ProviderStreamEvent.Usage(usage));
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return Fail(new(ProviderFailureKind.Protocol, "The server response could not be read."));
        }
    }

    // Called at EOF or at the end of the bounded optional usage tail, exactly once.
    public IReadOnlyList<ProviderStreamEvent> Complete()
    {
        if (closed) return [];
        if (!HasSemanticTerminal) return Fail(new(ProviderFailureKind.Protocol, "The Provider stream ended without a terminal marker.", RetryableTransport: true));
        if (finishReason is "length" or "max_tokens" or "max_output_tokens")
            return Fail(new(ProviderFailureKind.Protocol, "The Provider output was truncated by its token limit."));
        if (!producedOutput && calls.Count == 0)
            return Fail(new(ProviderFailureKind.Protocol, "The Provider completed without output."));
        var events = new List<ProviderStreamEvent>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (calls.Count > 0)
        {
            var batch = calls.Values.Select(call => FinalCall(call, seen)).ToImmutableArray();
            events.Add(new ProviderStreamEvent.ToolCallsReady(batch));
        }
        closed = true;
        events.Add(new ProviderStreamEvent.Completed(finishReason ?? "done"));
        return events;
    }

    public IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure)
    {
        if (closed) return [];
        closed = true;
        return [new ProviderStreamEvent.Failed(failure)];
    }

    private ProviderToolCall UpdateCall(JsonElement tool)
    {
        Require(tool.ValueKind == JsonValueKind.Object);
        var id = Text(tool, "id");
        int index;
        if (tool.TryGetProperty("index", out var wireIndex)) index = wireIndex.GetInt32();
        else if (!string.IsNullOrWhiteSpace(id) && calls.FirstOrDefault(p => p.Value.Id == id) is var found && found.Value is not null)
            index = found.Key;
        else index = calls.Count == 1 ? calls.Keys.Single() : calls.Count;
        Require(index >= 0);
        if (!calls.TryGetValue(index, out var pending))
        {
            Require(calls.Count < 1024);
            pending = new PendingCall($"chat_tool_{index}");
            calls.Add(index, pending);
        }
        if (!string.IsNullOrWhiteSpace(id))
        {
            Require(pending.Id is null || pending.Id == id);
            pending.Id = id;
        }
        if (tool.TryGetProperty("function", out var function) && function.ValueKind != JsonValueKind.Null)
        {
            Require(function.ValueKind == JsonValueKind.Object);
            if (Text(function, "name") is { } name && !string.IsNullOrWhiteSpace(name)) pending.Name = name;
            if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind != JsonValueKind.Null)
                pending.Append(arguments.ValueKind == JsonValueKind.String ? arguments.GetString()! : arguments.GetRawText());
        }
        Merge(pending.Metadata, tool);
        return pending.Snapshot();
    }

    private static ProviderToolCall FinalCall(PendingCall call, HashSet<string> seen)
    {
        var id = call.Id ?? call.Key;
        var arguments = string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments;
        string? cause = null;
        if (!Regex.IsMatch(id, "\\A[A-Za-z0-9_-]{1,128}\\z")) cause = "Provider returned an invalid tool call id";
        else if (!seen.Add(id)) cause = "Provider returned duplicate tool call ids";
        else if (!Regex.IsMatch(call.Name, "\\A[A-Za-z0-9_-]{1,64}\\z")) cause = "Provider ended before the tool name was complete";
        else
        {
            try
            {
                using var parsed = JsonDocument.Parse(arguments);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object) cause = "Provider ended before the tool arguments formed a complete JSON object";
            }
            catch (JsonException) { cause = "Provider ended before the tool arguments formed a complete JSON object"; }
        }
        var snapshot = call.Snapshot();
        if (cause is null) return new(call.Key, id, call.Name, arguments, snapshot.Metadata);
        // Reserved diagnostic call: the future executor must answer it without executing a tool.
        return new(call.Key, $"call_malformed_{Guid.NewGuid():N}", "agora_malformed_tool_call",
            JsonSerializer.Serialize(new { error = cause, original_name = call.Name[..Math.Min(call.Name.Length, 200)],
                original_arguments = arguments[..Math.Min(arguments.Length, 2000)] }), snapshot.Metadata);
    }

    private static string? Text(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        Require(field.ValueKind == JsonValueKind.String);
        return field.GetString();
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new JsonException("Invalid Chat stream shape.");
    }

    private static void Merge(JsonObject target, JsonElement source)
    {
        foreach (var property in source.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && target[property.Name] is JsonObject existing)
                Merge(existing, property.Value);
            else target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
    }

    private sealed class PendingCall(string key)
    {
        public string Key { get; } = key;
        public string? Id { get; set; }
        public string Name { get; set; } = "";
        public string Arguments { get; private set; } = "";
        public JsonObject Metadata { get; } = [];
        public ProviderToolCall Snapshot() => new(Key, Id, Name, Arguments, JsonSerializer.SerializeToElement(Metadata));
        public void Append(string fragment)
        {
            if (fragment.Length == 0) return;
            if (Arguments.Length >= 2 && fragment.Length >= 2)
            {
                if (fragment == Arguments) return;
                if (fragment.Length > Arguments.Length && fragment.StartsWith(Arguments, StringComparison.Ordinal))
                    Arguments = "";
                else if (fragment.Length >= 16 && fragment.Length * 2 >= Arguments.Length && Arguments.StartsWith(fragment, StringComparison.Ordinal))
                    return;
            }
            Require((long)Arguments.Length + fragment.Length <= 1_048_576);
            Arguments += fragment;
        }
    }
}
