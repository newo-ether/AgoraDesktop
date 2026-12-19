using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

// Protocol-local projection from the shared validated conversation messages into Responses items.
public static class OpenAiResponsesRequest
{
    public static JsonElement Compile(JsonElement chat)
    {
        var body = JsonNode.Parse(chat.GetRawText())!.AsObject();
        var input = new JsonArray();
        foreach (var message in chat.GetProperty("messages").EnumerateArray())
        {
            var role = message.GetProperty("role").GetString();
            bool replayedCalls = false;
            if (role == "tool")
            {
                input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = message.GetProperty("tool_call_id").GetString(),
                    ["output"] = message.GetProperty("content").GetString() });
                continue;
            }
            if (message.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(content.GetString()))
                    input.Add(new JsonObject { ["role"] = role, ["content"] = content.GetString() });
                else if (content.ValueKind == JsonValueKind.Array)
                    input.Add(new JsonObject { ["role"] = role, ["content"] = ProviderImageContent.Responses(content, role) });
            }
            if (message.TryGetProperty("agora_response_items", out var opaque))
                foreach (var item in opaque.EnumerateArray())
                {
                    input.Add(JsonNode.Parse(item.GetRawText()));
                    replayedCalls |= item.GetProperty("type").GetString() == "function_call";
                }
            if (!replayedCalls && message.TryGetProperty("tool_calls", out var calls))
                foreach (var call in calls.EnumerateArray())
                {
                    var function = call.GetProperty("function");
                    input.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = call.GetProperty("id").GetString(),
                        ["name"] = function.GetProperty("name").GetString(), ["arguments"] = function.GetProperty("arguments").GetString() });
                }
        }
        body.Remove("messages");
        body["input"] = input;
        if (body.Remove("max_tokens", out var limit))
        {
            if (body.ContainsKey("max_output_tokens")) throw new ArgumentException("Responses output limit has two owners.");
            body["max_output_tokens"] = limit;
        }
        if (body.ContainsKey("frequency_penalty") || body.ContainsKey("presence_penalty"))
            throw new ArgumentException("Configured penalty controls cannot be represented by this Responses request.");
        return JsonSerializer.SerializeToElement(body);
    }

    public static JsonArray CompileTools(JsonArray tools)
    {
        var result = new JsonArray();
        foreach (var tool in tools.OfType<JsonObject>())
        {
            var function = tool["function"]!.DeepClone().AsObject();
            function["type"] = "function";
            result.Add(function);
        }
        return result;
    }

    internal static void Validate(JsonElement body)
    {
        if (!body.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array || input.GetArrayLength() == 0)
            throw new ArgumentException("Responses input must be a nonempty item array.");
        var calls = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input.EnumerateArray())
        {
            var type = item.TryGetProperty("type", out var kind) ? kind.GetString() : "message";
            switch (type)
            {
                case "function_call":
                    var id = item.GetProperty("call_id").GetString()!;
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) throw new ArgumentException("Responses call identity is invalid or duplicated.");
                    calls.Add(id);
                    using (var arguments = JsonDocument.Parse(item.GetProperty("arguments").GetString()!))
                        if (arguments.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Responses arguments require an object.");
                    break;
                case "function_call_output":
                    if (!calls.Remove(item.GetProperty("call_id").GetString()!)) throw new ArgumentException("Unpaired Responses tool output.");
                    break;
                case "message":
                    if (calls.Count != 0) throw new ArgumentException("Responses tool outputs must precede a new message.");
                    if (item.GetProperty("role").GetString() is not ("user" or "assistant" or "system" or "developer"))
                        throw new ArgumentException("Invalid Responses role.");
                    break;
                case "reasoning":
                    bool hasReasoningId = item.TryGetProperty("id", out var reasoningId) && !string.IsNullOrWhiteSpace(reasoningId.GetString());
                    bool hasEncrypted = item.TryGetProperty("encrypted_content", out var encrypted) && !string.IsNullOrWhiteSpace(encrypted.GetString());
                    if (!hasReasoningId && !hasEncrypted)
                        throw new ArgumentException("Opaque Responses item has no identity.");
                    break;
                case "web_search_call":
                    if (!item.TryGetProperty("id", out var itemId) || string.IsNullOrWhiteSpace(itemId.GetString()))
                        throw new ArgumentException("Opaque Responses item has no identity.");
                    break;
                default: throw new ArgumentException("Unsupported Responses history item.");
            }
        }
        if (calls.Count != 0) throw new ArgumentException("Responses tool calls have no complete result set.");
    }
}
