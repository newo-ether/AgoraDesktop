using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Providers;

public static class GeminiRequest
{
    public static JsonElement Compile(JsonElement chat)
    {
        var body = JsonNode.Parse(chat.GetRawText())!.AsObject();
        var generation = body["generationConfig"]?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var (source, target) in new[] { ("temperature", "temperature"), ("max_tokens", "maxOutputTokens"),
            ("top_p", "topP"), ("frequency_penalty", "frequencyPenalty"), ("presence_penalty", "presencePenalty") })
            if (body.Remove(source, out var value))
            {
                if (generation.ContainsKey(target)) throw new ArgumentException("Gemini generation option has two owners: " + target);
                generation[target] = value;
            }
        var contents = new JsonArray();
        var system = new List<string>();
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in chat.GetProperty("messages").EnumerateArray())
        {
            var role = message.GetProperty("role").GetString();
            var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            if (role is "system" or "developer") { if (!string.IsNullOrWhiteSpace(text)) system.Add(text); continue; }
            var parts = new JsonArray();
            if (role == "tool")
            {
                var id = message.GetProperty("tool_call_id").GetString()!;
                if (!callNames.TryGetValue(id, out var name)) throw new ArgumentException("Gemini result has no call identity.");
                parts.Add(new JsonObject { ["functionResponse"] = new JsonObject { ["id"] = id, ["name"] = name,
                    ["response"] = ToolResponse(text ?? "") } });
                role = "user";
            }
            else
            {
                role = role == "assistant" ? "model" : role;
                var replay = message.TryGetProperty("agora_gemini_parts", out var saved) ? saved.EnumerateArray().ToArray() : [];
                if (replay.Length == 0 && content.ValueKind == JsonValueKind.Array)
                    foreach (var part in ProviderImageContent.Gemini(content)) parts.Add(part?.DeepClone());
                else if (replay.Length == 0 && !string.IsNullOrWhiteSpace(text)) parts.Add(new JsonObject { ["text"] = text });
                foreach (var part in replay) parts.Add(JsonNode.Parse(part.GetRawText()));
                if (message.TryGetProperty("tool_calls", out var calls))
                    foreach (var call in calls.EnumerateArray())
                    {
                        var id = call.GetProperty("id").GetString()!;
                        var function = call.GetProperty("function");
                        callNames.Add(id, function.GetProperty("name").GetString()!);
                        if (replay.Any(part => part.TryGetProperty("functionCall", out var existing) && existing.GetProperty("id").GetString() == id)) continue;
                        parts.Add(new JsonObject { ["functionCall"] = new JsonObject { ["id"] = id, ["name"] = function.GetProperty("name").GetString(),
                            ["args"] = JsonNode.Parse(function.GetProperty("arguments").GetString()!) } });
                    }
            }
            if (parts.Count == 0) continue;
            if (contents.LastOrDefault() is JsonObject previous && previous["role"]?.GetValue<string>() == role)
                foreach (var part in parts) previous["parts"]!.AsArray().Add(part?.DeepClone());
            else contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }
        body.Remove("messages");
        body["contents"] = contents;
        body["generationConfig"] = generation;
        if (system.Count > 0) body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = string.Join("\n\n", system) }) };
        return JsonSerializer.SerializeToElement(body);
    }

    public static JsonArray CompileTools(JsonArray tools) => new(new JsonObject { ["function_declarations"] = new JsonArray(tools.OfType<JsonObject>()
        .Select(tool => tool["function"]!.DeepClone()).ToArray()) });

    private static JsonObject ToolResponse(string text)
    {
        try { if (JsonNode.Parse(text) is JsonObject result) return result; }
        catch (JsonException) { }
        return new JsonObject { ["result"] = text };
    }

    internal static void Validate(JsonElement body)
    {
        var contents = body.GetProperty("contents");
        Require(contents.ValueKind == JsonValueKind.Array && contents.GetArrayLength() > 0);
        Require(!body.TryGetProperty("n", out _) && !body.TryGetProperty("stream_options", out _));
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        bool requiresSignature = body.GetProperty("model").GetString()!.Contains("gemini-3", StringComparison.OrdinalIgnoreCase);
        foreach (var content in contents.EnumerateArray())
        {
            var role = content.GetProperty("role").GetString();
            Require(role is "user" or "model" && role != previous && (previous is not null || role == "user") && (pending.Count == 0 || role == "user"));
            previous = role;
            var parts = content.GetProperty("parts");
            Require(parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() > 0);
            bool resultsEnded = false;
            foreach (var part in parts.EnumerateArray())
            {
                bool call = part.TryGetProperty("functionCall", out var function);
                bool result = part.TryGetProperty("functionResponse", out var response);
                bool text = part.TryGetProperty("text", out var value);
                bool code = part.TryGetProperty("executableCode", out _);
                bool codeResult = part.TryGetProperty("codeExecutionResult", out _);
                bool image = part.TryGetProperty("inlineData", out var inline);
                Require(new[] { call, result, text, code, codeResult, image }.Count(v => v) == 1);
                if (image) Require(role == "user" && !string.IsNullOrWhiteSpace(inline.GetProperty("mimeType").GetString()) &&
                    !string.IsNullOrWhiteSpace(inline.GetProperty("data").GetString()));
                if (!result) { Require(pending.Count == 0 || role == "model"); resultsEnded = true; }
                if (text) Require(value.ValueKind == JsonValueKind.String && (!string.IsNullOrWhiteSpace(value.GetString()) ||
                    part.TryGetProperty("thoughtSignature", out var textSignature) && !string.IsNullOrWhiteSpace(textSignature.GetString())));
                if (code || codeResult) Require(role == "model");
                if (call)
                {
                    var id = function.GetProperty("id").GetString()!;
                    var name = function.GetProperty("name").GetString()!;
                    Require(role == "model" && SafeId(id) && SafeName(name) && seen.Add(id) && function.GetProperty("args").ValueKind == JsonValueKind.Object);
                    if (requiresSignature) Require(part.TryGetProperty("thoughtSignature", out var signature) && !string.IsNullOrWhiteSpace(signature.GetString()));
                    pending.Add(id, name);
                }
                if (result)
                {
                    var id = response.GetProperty("id").GetString()!;
                    Require(role == "user" && !resultsEnded && pending.Remove(id, out var name) && name == response.GetProperty("name").GetString() &&
                        response.GetProperty("response").ValueKind == JsonValueKind.Object);
                }
            }
            Require(role == "model" || pending.Count == 0);
        }
        Require(previous == "user" && pending.Count == 0);
        if (body.TryGetProperty("generationConfig", out var generation))
        {
            if (generation.TryGetProperty("maxOutputTokens", out var max)) Require(max.TryGetInt32(out var n) && n > 0);
            if (generation.TryGetProperty("topP", out var top)) Require(top.TryGetDouble(out var p) && p is >= 0 and <= 1);
        }
    }
    private static bool SafeId(string? value) => Regex.IsMatch(value ?? "", "\\A[A-Za-z0-9_-]{1,128}\\z");
    private static bool SafeName(string? value) => Regex.IsMatch(value ?? "", "\\A[A-Za-z0-9_-]{1,64}\\z");
    private static void Require(bool valid) { if (!valid) throw new ArgumentException("Invalid compiled Gemini request."); }
}
