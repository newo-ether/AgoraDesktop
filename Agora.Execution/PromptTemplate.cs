using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record CompiledPrompt(string? System, string UserBefore = "", string UserAfter = "",
    string AssistantBefore = "", string AssistantAfter = "")
{
    private (string Before, string After) Wrappers(StoredMessage message, string text)
    {
        if (text.Length == 0 || new[] { "tool_", "result_", "compact_", "context_summary_", "api_initial_user_", "api_compact_continuation_" }
            .Any(prefix => message.Id.StartsWith(prefix, StringComparison.Ordinal))) return ("", "");
        var (before, after) = message.Role switch
        {
            StoredMessageRole.User => (UserBefore, UserAfter),
            StoredMessageRole.Model => (AssistantBefore, AssistantAfter),
            _ => ("", "")
        };
        if (before.Length == 0 && after.Length == 0) return ("", "");
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(message.Timestamp).LocalDateTime;
        string model = PromptTemplate.ModelName(message.ModelName ?? "");
        string Resolve(string wrapper) => Regex.Replace(wrapper, @"\{(sent_time|sent_date|message_model_id)\}", match => match.Groups[1].Value switch
        {
            "sent_time" => timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            "sent_date" => timestamp.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture),
            _ => model
        });
        return (Resolve(before), Resolve(after));
    }

    internal string Project(StoredMessage message, string text)
    {
        var (before, after) = Wrappers(message, text);
        return before + text + after;
    }

    internal void ProjectGeminiHistory(JsonObject ordinary, StoredMessage message, string text)
    {
        if (ordinary["agora_gemini_parts"] is not JsonArray parts) return;
        var (before, after) = Wrappers(message, text);
        if (before.Length != 0) parts.Insert(0, new JsonObject { ["text"] = before });
        if (after.Length != 0) parts.Add(new JsonObject { ["text"] = after });
    }
}

internal static class PromptTemplate
{
    private sealed record Item(string Type, string Value)
    {
        internal bool IsPrompt => Type == "PREDEFINED" && Value == "prompt";
    }

    internal static string ModelName(string model) => model.IndexOf(':') is var index && index >= 0 ? model[(index + 1)..] : model;

    internal static IReadOnlyDictionary<string, string> Values(DateTimeOffset now, string model, string active, string skills, string memoryCatalog = "")
    {
        var local = now.LocalDateTime;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["time"] = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            ["date"] = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["sent_time"] = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            ["sent_date"] = local.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture),
            ["current_model_id"] = ModelName(model), ["model_id"] = ModelName(model), ["message_model_id"] = "",
            ["active_memory"] = active, ["skill_catalog"] = skills, ["memory_catalog"] = memoryCatalog
        };
    }

    internal static CompiledPrompt Compile(JsonElement entry, IReadOnlyDictionary<string, string> values)
    {
        var system = Read(entry, "systemItems");
        string content = entry.TryGetProperty("content", out var raw) && raw.ValueKind == JsonValueKind.String ? raw.GetString()! : "";
        string? prompt = system.Count > 0 ? Compile(system, values) : string.IsNullOrWhiteSpace(content) ? null : content;
        var user = Read(entry, "userItems");
        if (user.Count == 0) user = [.. Read(entry, "userPrependItems"), new("PREDEFINED", "prompt"), .. Read(entry, "userPostpendItems")];
        var (userBefore, userAfter) = Split(user, values);
        var (assistantBefore, assistantAfter) = Split(Read(entry, "assistantItems"), values);
        return new(string.IsNullOrEmpty(prompt) ? null : prompt, userBefore, userAfter, assistantBefore, assistantAfter);
    }

    internal static IEnumerable<string> Variables(JsonElement entry)
    {
        var system = Read(entry, "systemItems");
        var user = Read(entry, "userItems");
        if (user.Count == 0) user = [.. Read(entry, "userPrependItems"), .. Read(entry, "userPostpendItems")];
        return system.Concat(user).Concat(Read(entry, "assistantItems"))
            .Where(item => item.Type == "PREDEFINED").Select(item => item.Value).ToArray();
    }

    internal static IEnumerable<string> LegacyVariables(string template) =>
        Regex.Matches(template, @"\{([a-z_]+)\}").Select(match => match.Groups[1].Value);

    internal static string ExpandLegacy(string template, IReadOnlyDictionary<string, string> values) =>
        Regex.Replace(template, @"\{(time|date|sent_time|sent_date|active_memory|memory_catalog|skill_catalog|current_model_id|model_id|message_model_id)\}",
            match => values[match.Groups[1].Value]);

    private static List<Item> Read(JsonElement entry, string key)
    {
        if (!entry.TryGetProperty(key, out var array)) return [];
        if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Prompt template items must be an array.");
        return array.EnumerateArray().Select(item =>
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() is not ("CUSTOM" or "PREDEFINED") || !item.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Prompt template item is invalid.");
            return new Item(type.GetString()!, value.GetString()!);
        }).ToList();
    }

    private static string Compile(IEnumerable<Item> items, IReadOnlyDictionary<string, string> values, bool perMessage = false) =>
        string.Concat(items.Select(item => item.Type == "CUSTOM" ? item.Value :
            !(perMessage && item.Value is "sent_time" or "sent_date" or "message_model_id") && values.TryGetValue(item.Value, out var value)
                ? value : "{" + item.Value + "}"));

    private static (string Before, string After) Split(List<Item> items, IReadOnlyDictionary<string, string> values)
    {
        int index = items.FindIndex(item => item.IsPrompt);
        if (index < 0) return (Compile(items, values, true), "");
        return (Compile(items.Take(index), values, true), Compile(items.Skip(index + 1).Where(item => !item.IsPrompt), values, true));
    }
}
