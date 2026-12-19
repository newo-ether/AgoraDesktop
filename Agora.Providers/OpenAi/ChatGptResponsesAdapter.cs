using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Providers;

/// <summary>
/// ChatGPT-plan (SIWC) request &amp; model list adaptations mirroring Android's ChatGptProvider.kt
/// and OpenAiPromptPrefix.kt: stateless streamed Responses requests, developer-role prefix for
/// GPT-6.2+, namespace-wrapped function tools, priority service tier, and visibility-filtered model slugs.
/// </summary>
public static partial class ChatGptResponsesAdapter
{
    public const string ToolNamespace = "agora";
    public const string ToolNamespaceDescription = "Tools provided by the Agora app.";

    [GeneratedRegex(@"^gpt-(\d+)(?:[.-](\d{1,2}))?(?:-|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GptVersionRegex();

    public static bool UsesInstructionSuffix(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var match = GptVersionRegex().Match(model.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, out int major)) return false;
        int minor = match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out int parsedMinor) ? parsedMinor : 0;
        return major > 6 || (major == 6 && minor >= 2);
    }

    public static void Transform(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        string model = StringValue(body, "model") ?? "";
        bool useDeveloperPrefix = UsesInstructionSuffix(model);
        var instructions = new List<string>();
        var nextInput = new JsonArray();

        if (body["input"] is JsonArray input)
        {
            foreach (var entry in input)
            {
                if (entry is not JsonObject item) continue;
                var type = StringValue(item, "type");
                var role = StringValue(item, "role");
                if ((type is null or "message") && role == "system")
                {
                    if (useDeveloperPrefix)
                    {
                        var clone = item.DeepClone().AsObject();
                        clone.Remove("id");
                        clone["role"] = "developer";
                        nextInput.Add(clone);
                    }
                    else
                    {
                        var text = ExtractMessageText(item["content"]);
                        if (!string.IsNullOrWhiteSpace(text)) instructions.Add(text);
                    }
                    continue;
                }
                if (type == "web_search_call")
                {
                    if (!string.IsNullOrWhiteSpace(StringValue(item, "id")))
                        nextInput.Add(item.DeepClone());
                    continue;
                }
                if (type == "reasoning")
                {
                    if (!string.IsNullOrWhiteSpace(StringValue(item, "encrypted_content")))
                    {
                        var clone = item.DeepClone().AsObject();
                        clone.Remove("id");
                        nextInput.Add(clone);
                    }
                    continue;
                }
                if (type == "function_call")
                {
                    var clone = item.DeepClone().AsObject();
                    clone.Remove("id");
                    if (clone["namespace"] is null) clone["namespace"] = ToolNamespace;
                    nextInput.Add(clone);
                    continue;
                }
                var stripped = item.DeepClone().AsObject();
                stripped.Remove("id");
                nextInput.Add(stripped);
            }
        }
        body["input"] = nextInput;

        if (body["tools"] is JsonArray tools)
        {
            var functions = new JsonArray();
            var others = new JsonArray();
            foreach (var entry in tools)
            {
                if (entry is JsonObject tool && StringValue(tool, "type") == "function")
                    functions.Add(tool.DeepClone());
                else if (entry is not null)
                    others.Add(entry.DeepClone());
            }
            var grouped = new JsonArray();
            if (functions.Count > 0)
            {
                grouped.Add(new JsonObject
                {
                    ["type"] = "namespace",
                    ["name"] = ToolNamespace,
                    ["description"] = ToolNamespaceDescription,
                    ["tools"] = functions
                });
            }
            foreach (var other in others) grouped.Add(other?.DeepClone());
            if (grouped.Count > 0) body["tools"] = grouped;
            else body.Remove("tools");
        }

        if (StringValue(body, "service_tier") == "fast")
            body["service_tier"] = "priority";

        body["store"] = false;
        body["stream"] = true;
        body["include"] = new JsonArray("reasoning.encrypted_content");

        var joinedInstructions = string.Join("\n\n", instructions.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (!string.IsNullOrWhiteSpace(joinedInstructions)) body["instructions"] = joinedInstructions;
        else body.Remove("instructions");

        if (body["reasoning"] is JsonObject reasoning)
            reasoning.Remove("max_tokens");

        body.Remove("chat_template_kwargs");
        body.Remove("reasoning_effort");
        body.Remove("thinking_budget");
        body.Remove("temperature");
        body.Remove("max_output_tokens");
        body.Remove("top_p");
    }

    public static IReadOnlyList<string> ParseModels(JsonObject root)
    {
        if (root["models"] is not JsonArray array) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var item in array.OfType<JsonObject>())
        {
            var visibility = StringValue(item, "visibility") ?? "list";
            if (!string.Equals(visibility, "list", StringComparison.Ordinal)) continue;
            var id = StringValue(item, "slug") ?? StringValue(item, "id");
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) result.Add(id);
        }
        return result;
    }

    public static bool IsValidSessionHeader(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        foreach (char ch in sessionId)
            if (ch < '!' || ch > '~') return false;
        return true;
    }

    private static string ExtractMessageText(JsonNode? content)
    {
        if (content is JsonValue value && value.TryGetValue<string>(out var text))
            return text;
        if (content is JsonArray parts)
        {
            var lines = new List<string>();
            foreach (var part in parts.OfType<JsonObject>())
                if (StringValue(part, "text") is { } partText) lines.Add(partText);
            return string.Join("\n", lines);
        }
        return "";
    }

    private static string? StringValue(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
