using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Providers;

// Messages API owns its block shapes; the agent lifecycle still consumes ordinary semantic events.
public static class AnthropicRequest
{
    public static JsonElement Compile(JsonElement chat)
    {
        var body = JsonNode.Parse(chat.GetRawText())!.AsObject();
        foreach (var unsupported in new[] { "frequency_penalty", "presence_penalty", "n", "stream_options" })
            if (body.ContainsKey(unsupported)) throw new ArgumentException("Configured option is not supported by Anthropic: " + unsupported);
        var messages = new JsonArray();
        var systems = new List<string>();
        foreach (var message in chat.GetProperty("messages").EnumerateArray())
        {
            var role = message.GetProperty("role").GetString();
            var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            if (role is "system" or "developer") { if (!string.IsNullOrWhiteSpace(text)) systems.Add(text); continue; }
            var blocks = new JsonArray();
            if (role == "tool")
            {
                role = "user";
                blocks.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = message.GetProperty("tool_call_id").GetString(), ["content"] = text ?? "" });
            }
            else
            {
                if (message.TryGetProperty("agora_anthropic_blocks", out var signed))
                    foreach (var block in signed.EnumerateArray()) blocks.Add(JsonNode.Parse(block.GetRawText()));
                if (content.ValueKind == JsonValueKind.Array)
                    foreach (var part in ProviderImageContent.Anthropic(content)) blocks.Add(part?.DeepClone());
                else if (!string.IsNullOrWhiteSpace(text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                if (message.TryGetProperty("tool_calls", out var calls))
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.GetProperty("function");
                        blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.GetProperty("id").GetString(),
                            ["name"] = function.GetProperty("name").GetString(), ["input"] = JsonNode.Parse(function.GetProperty("arguments").GetString()!) });
                    }
            }
            if (blocks.Count == 0) continue;
            if (messages.LastOrDefault() is JsonObject previous && previous["role"]?.GetValue<string>() == role)
                foreach (var block in blocks) previous["content"]!.AsArray().Add(block?.DeepClone());
            else messages.Add(new JsonObject { ["role"] = role, ["content"] = blocks });
        }
        body["messages"] = messages;
        if (systems.Count > 0) body["system"] = string.Join("\n\n", systems);
        if (!body.ContainsKey("max_tokens")) body["max_tokens"] = 4096;
        if (body["thinking"] is JsonObject thinking && thinking["type"]?.GetValue<string>() == "enabled")
        {
            body.Remove("temperature");
            if (body["top_p"] is JsonValue top && (!top.TryGetValue<double>(out var p) || p < 0.95 || p > 1))
                throw new ArgumentException("Manual Anthropic thinking requires top_p in 0.95..1.");
        }
        return JsonSerializer.SerializeToElement(body);
    }

    public static JsonArray CompileTools(JsonArray tools) => new(tools.OfType<JsonObject>().Select(tool =>
    {
        var function = tool["function"]!.AsObject();
        return (JsonNode)new JsonObject { ["name"] = function["name"]!.DeepClone(),
            ["description"] = function["description"]?.DeepClone(), ["input_schema"] = function["parameters"]!.DeepClone() };
    }).ToArray());

    internal static void Validate(JsonElement body)
    {
        Require(body.TryGetProperty("max_tokens", out var max) && max.TryGetInt32(out var limit) && limit > 0);
        if (body.TryGetProperty("thinking", out var thinking))
        {
            var type = thinking.GetProperty("type").GetString();
            Require(type is "enabled" or "adaptive" or "disabled");
            if (type == "enabled") Require(thinking.TryGetProperty("budget_tokens", out var budget) && budget.TryGetInt32(out var count) && count >= 1024 && count < max.GetInt32());
            else Require(!thinking.TryGetProperty("budget_tokens", out _));
            if (type == "disabled") Require(!thinking.TryGetProperty("display", out _));
        }
        if (body.TryGetProperty("top_p", out var topP)) Require(topP.TryGetDouble(out var p) && p is >= 0 and <= 1);
        if (body.TryGetProperty("output_config", out _))
            Require(body.TryGetProperty("thinking", out var configured) && configured.GetProperty("type").GetString() is "adaptive" or "disabled");
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        var messages = body.GetProperty("messages");
        Require(messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0);
        foreach (var message in messages.EnumerateArray())
        {
            var role = message.GetProperty("role").GetString();
            Require(role is "user" or "assistant" && role != previous && (previous is not null || role == "user"));
            previous = role;
            var content = message.GetProperty("content");
            Require(pending.Count == 0 || role == "user");
            Require(content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0);
            bool resultsEnded = false;
            bool thinkingEnded = false;
            foreach (var block in content.EnumerateArray())
            {
                var type = block.GetProperty("type").GetString();
                if (type != "tool_result") { Require(pending.Count == 0 || role == "assistant"); resultsEnded = true; }
                if (type is not ("thinking" or "redacted_thinking")) thinkingEnded = true;
                switch (type)
                {
                    case "image":
                        var source = block.GetProperty("source");
                        Require(role == "user" && source.GetProperty("type").GetString() == "base64" &&
                            source.GetProperty("media_type").GetString() is "image/png" or "image/jpeg" or "image/gif" or "image/webp" &&
                            !string.IsNullOrWhiteSpace(source.GetProperty("data").GetString()));
                        break;
                    case "text": Require(!string.IsNullOrWhiteSpace(block.GetProperty("text").GetString())); break;
                    case "thinking":
                        Require(role == "assistant" && !thinkingEnded && !string.IsNullOrWhiteSpace(block.GetProperty("thinking").GetString()) &&
                            !string.IsNullOrWhiteSpace(block.GetProperty("signature").GetString())); break;
                    case "redacted_thinking": Require(role == "assistant" && !thinkingEnded && !string.IsNullOrWhiteSpace(block.GetProperty("data").GetString())); break;
                    case "tool_use":
                        var id = block.GetProperty("id").GetString()!;
                        Require(role == "assistant" && SafeId(id) && seen.Add(id) && SafeName(block.GetProperty("name").GetString()) &&
                            block.GetProperty("input").ValueKind == JsonValueKind.Object);
                        pending.Add(id);
                        break;
                    case "tool_result": Require(role == "user" && !resultsEnded && pending.Remove(block.GetProperty("tool_use_id").GetString()!)); break;
                    default: throw new ArgumentException("Unsupported Anthropic history block.");
                }
            }
            Require(role == "assistant" || pending.Count == 0);
        }
        Require(previous == "user" && pending.Count == 0);
        if (!body.TryGetProperty("tools", out var tools)) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
            Require(SafeName(tool.GetProperty("name").GetString()) && names.Add(tool.GetProperty("name").GetString()!) && tool.GetProperty("input_schema").ValueKind == JsonValueKind.Object);
    }
    private static bool SafeId(string? id) => Regex.IsMatch(id ?? "", "\\A[A-Za-z0-9_-]{1,128}\\z");
    private static bool SafeName(string? name) => Regex.IsMatch(name ?? "", "\\A[A-Za-z0-9_-]{1,64}\\z");
    private static void Require(bool condition) { if (!condition) throw new ArgumentException("Invalid compiled Anthropic request."); }
}
