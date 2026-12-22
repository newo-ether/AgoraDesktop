using System.Text.Encodings.Web;
using System.Text.Json;

namespace Agora.Execution;

// Price the provider projection. Never tokenize the wire JSON, escaped text or inline media bytes.
public static class ContextTokenEstimate
{
    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int CountText(string text) => O200kCounter.Count(text);

    public static int CountRequest(JsonElement payload, JsonElement? tools = null) =>
        Measure(payload, tools, Text(payload, "model")).Total;

    internal sealed record Estimate(int System, int Tools, long[] Rows, IReadOnlyList<ContextImageEstimate> Images)
    {
        internal int Messages => Margin(Rows.Sum());
        internal int Total => (int)Math.Min(int.MaxValue, (long)System + Tools + Messages);
    }

    internal static int Margin(long tokens) => (int)Math.Min(int.MaxValue, (tokens * 11 + 9) / 10);

    internal static Estimate Measure(JsonElement payload, JsonElement? tools, string? model, bool initialUserPrompt = false, int trailingMessages = 0)
    {
        var costs = ModelTokenCosts.For("provider:" + model);
        var messages = payload.GetProperty(payload.TryGetProperty("messages", out _) ? "messages" : "input");
        long[] rows = new long[messages.GetArrayLength()];
        var images = new List<ContextImageEstimate>();
        long prompt = 0, definitions = 0;
        var pending = new Dictionary<string, long>(StringComparer.Ordinal);
        int index = 0;
        foreach (var message in messages.EnumerateArray())
        {
            long raw = costs.PerMessage + Message(message, costs, images);
            // Compose normalizes the matching name and arguments onto the result segment.
            // Only the result row pays for its output, never the mirrored checkpoint text.
            if (message.TryGetProperty("tool_calls", out var calls))
                foreach (var call in calls.EnumerateArray())
                    if (Text(call, "id") is { Length: > 0 } id) pending[id] = Function(call.GetProperty("function"));
            if (Text(message, "role") == "tool" && pending.Remove(Text(message, "tool_call_id"), out long request))
                raw += request;
            if (Text(message, "role") is "system" or "developer" || (initialUserPrompt && index == rows.Length - 1 - trailingMessages))
                prompt += raw;
            else rows[index] = raw;
            index++;
        }
        if (tools is { ValueKind: JsonValueKind.Array } schemas && schemas.GetArrayLength() > 0)
        {
            definitions = costs.ToolSetOverhead;
            foreach (var tool in schemas.EnumerateArray())
                definitions += costs.PerToolDefinition + Definition(tool);
        }
        if (prompt != 0 || definitions != 0 || rows.Length != 0)
        {
            prompt += costs.RequestOverhead;
            if (!messages.EnumerateArray().Any(m => Text(m, "role") is "system" or "developer"))
                prompt += costs.PerMessage;
        }
        int fixedTotal = Margin(prompt + definitions);
        int system = Margin(prompt);
        return new Estimate(system, fixedTotal - system, rows, images.AsReadOnly());
    }

    private static long Message(JsonElement message, ModelTokenCosts costs, List<ContextImageEstimate> images)
    {
        int ImageTokens(JsonElement part)
        {
            var image = ImageTokenEstimate.Measure(part, costs);
            images.Add(image);
            return image.Tokens;
        }

        long total = CountText(Text(message, "reasoning_content"));
        bool replayCalls = false;
        if (message.TryGetProperty("agora_gemini_parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                total += CountText(Text(part, "text")) + (long)CountText(Text(part, "thoughtSignature"));
                if (part.TryGetProperty("functionCall", out var call))
                {
                    replayCalls = true;
                    total += costs.PerToolCall + Function(call);
                }
            }
        }
        else if (message.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String) total += CountText(content.GetString()!);
            if (content.ValueKind == JsonValueKind.Array)
                foreach (var part in content.EnumerateArray())
                    total += Text(part, "type") switch
                    {
                        "text" or "input_text" or "output_text" => CountText(Text(part, "text")),
                        "image_url" or "input_image" => ImageTokens(part),
                        _ => 0
                    };
        }
        if (message.TryGetProperty("agora_response_items", out var items))
            foreach (var item in items.EnumerateArray())
            {
                replayCalls |= Text(item, "type") == "function_call";
                total += JsonCost(item);
            }
        if (message.TryGetProperty("agora_anthropic_blocks", out var blocks))
            foreach (var block in blocks.EnumerateArray()) total += JsonCost(block);
        if (message.TryGetProperty("server_tool_calls", out var server))
            foreach (var call in server.EnumerateArray()) total += JsonCost(call);
        if (Text(message, "type") == "function_call") total += costs.PerToolCall + Function(message);
        else if (message.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String)
            total += CountText(output.GetString()!);
        if (Text(message, "role") == "tool" || Text(message, "type") == "function_call_output")
            total += costs.PerToolCall;
        if (!replayCalls && message.TryGetProperty("tool_calls", out var calls))
            foreach (var call in calls.EnumerateArray()) total += costs.PerToolCall + Function(call.GetProperty("function"));
        return total;
    }

    private static long Function(JsonElement function) =>
        (long)CountText(Text(function, "name")) + (function.TryGetProperty("args", out var args)
            ? JsonCost(args) : CountText(Text(function, "arguments")));

    internal static int ToolTokens(JsonElement tool, string model)
    {
        var costs = ModelTokenCosts.For("provider:" + model);
        return Margin(costs.PerToolDefinition + Definition(tool));
    }

    private static long Definition(JsonElement tool)
    {
        if (!tool.TryGetProperty("function", out var function))
            return CountText(Text(tool, "type") switch
            {
                "deepseek_web_search" or "web_search_preview" => "web_search",
                "" when tool.TryGetProperty("google_search", out _) => "google_search",
                "" when tool.TryGetProperty("code_execution", out _) => "code_execution",
                var name => name
            });
        long raw = (long)CountText(Text(tool, "type")) + CountText(Text(function, "name")) +
            CountText(Text(function, "description"));
        if (function.TryGetProperty("parameters", out var schema)) raw += Schema(schema);
        return raw;
    }

    internal static JsonElement PricingDefinitions(this AgentToolRegistry registry, OpenAiChatConfiguration configuration)
    {
        var definitions = registry.Definitions();
        if (!configuration.ToolsDisabled)
            foreach (var hosted in registry.Hosted)
            {
                if (hosted?["type"]?.GetValue<string>() == "deepseek_web_search" && definitions.Count != 0 &&
                    (!configuration.Options.Element.TryGetProperty("thinking", out var thinking) ||
                        thinking.ValueKind != JsonValueKind.Object || Text(thinking, "type") != "enabled")) continue;
                definitions.Add(hosted?.DeepClone());
            }
        return JsonSerializer.SerializeToElement(definitions);
    }

    private static long Schema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            schema.EnumerateObject().Any(p => p.Name is not ("type" or "description" or "properties" or "items" or "required")))
            return JsonCost(schema);
        long cost = (long)CountText(Text(schema, "type")) + CountText(Text(schema, "description"));
        if (schema.TryGetProperty("items", out var items)) cost += Schema(items);
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            foreach (var field in properties.EnumerateObject()) cost += CountText(field.Name) + Schema(field.Value);
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            foreach (var name in required.EnumerateArray())
                if (name.ValueKind == JsonValueKind.String) cost += CountText(name.GetString()!);
        return cost;
    }

    private static string Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    // Normalized JSON is only used to count opaque protocol objects, never sent or persisted.
    private static int JsonCost(JsonElement value) => CountText(JsonSerializer.Serialize(value, CompactJson));
}

internal sealed record PreparedGuidance(DirectSendRequest Request, Func<ExecutionContext, Task<ExecutionOutcome>> Worker);
