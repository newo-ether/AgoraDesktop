using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record NativePromptPlan(JsonArray Original, JsonArray Prompts, IReadOnlyDictionary<string, string> IdMap, int Count)
{
    internal void Publish(JsonObject settings)
    {
        // Conversation staging has already consumed IdMap. Replanning only the
        // prompts here could point those conversations at another definition.
        if (!JsonNode.DeepEquals(settings["systemPrompts"] ?? new JsonArray(), Original))
            throw new InvalidOperationException("System prompts changed during import. Please try again.");
        settings["systemPrompts"] = Prompts.DeepClone();
    }

    internal string? Resolve(string? id) => id is null ? null : IdMap.GetValueOrDefault(id) ??
        ResolveExisting(Prompts, id);

    internal static string? ResolveExisting(JsonArray? prompts, string? id) =>
        id != null && prompts?.OfType<JsonObject>().Any(item => item["id"]?.GetValue<string>() == id) == true ? id : null;
}

internal static class NativePromptArchive
{
    internal static JsonArray Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException("System Prompts must be an array.");
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(id.GetString()) || !identities.Add(id.GetString()!) ||
                !entry.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String ||
                entry.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("System Prompt identity or content is invalid.");
            _ = PromptTemplate.Compile(entry, new Dictionary<string, string>());
        }
        return JsonNode.Parse(value.GetRawText())!.AsArray();
    }

    internal static NativePromptPlan Plan(JsonArray current, JsonArray imported, bool replace)
    {
        var merged = replace ? new JsonArray() : current.DeepClone().AsArray();
        var titles = merged.OfType<JsonObject>().Select(item => item["title"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prompt in imported.OfType<JsonObject>())
        {
            string id = prompt["id"]!.GetValue<string>();
            var existing = merged.OfType<JsonObject>().SingleOrDefault(item => item["id"]!.GetValue<string>() == id);
            if (existing is not null && JsonNode.DeepEquals(Normalized(existing), Normalized(prompt))) { map.Add(id, id); continue; }
            var restored = prompt.DeepClone().AsObject();
            string target = existing is null ? id : Guid.NewGuid().ToString();
            string title = prompt["title"]!.GetValue<string>(), originalTitle = title;
            if (!replace && titles.Contains(title))
            {
                title = originalTitle + " (imported)";
                int suffix = 2;
                while (titles.Contains(title)) title = originalTitle + " (imported) " + suffix++;
            }
            restored["id"] = target; restored["title"] = title;
            merged.Add(restored); titles.Add(title); map.Add(id, target);
        }
        return new(current, merged, map, imported.Count);
    }

    private static JsonObject Normalized(JsonObject entry)
    {
        var normalized = entry.DeepClone().AsObject();
        normalized["content"] ??= "";
        foreach (string field in new[] { "systemItems", "userItems", "assistantItems", "userPrependItems", "userPostpendItems" })
            normalized[field] ??= new JsonArray();
        return normalized;
    }
}
