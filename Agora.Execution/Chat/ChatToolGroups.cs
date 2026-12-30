using System.Text.Json.Nodes;

namespace Agora.Execution;

internal static class ChatToolGroups
{
    internal const string HistoryGroup = "past_conversations";

    internal static HashSet<string> DisabledGroups(JsonObject settings) =>
        (settings["disabledToolGroups"] as JsonArray)?.OfType<JsonValue>()
            .Select(entry => entry.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];

    internal static JsonObject Patch(JsonObject settings, IReadOnlyDictionary<string, bool> changes)
    {
        var patch = new JsonObject();
        var disabled = DisabledGroups(settings);
        // Linked groups follow their own feature switch; ids older builds stored for them are dropped.
        foreach (var (group, enabled) in changes)
        {
            if (group is "web" or "terminal")
            {
                disabled.Remove("web"); disabled.Remove("terminal");
                patch[group == "web" ? "webSearchEnabled" : "shellEnabled"] = enabled;
            }
            else if (enabled) disabled.Remove(group);
            else disabled.Add(group);
        }
        patch["disabledToolGroups"] = new JsonArray(disabled.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return patch;
    }

    internal static bool Independent(string key) =>
        key is "memory" or "skills" or HistoryGroup or "image" or "todo" or "subagent" or "automation" or "ask_user" or "mcp";
}
