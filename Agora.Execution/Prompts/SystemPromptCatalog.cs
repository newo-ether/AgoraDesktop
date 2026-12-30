using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record SystemPromptChoice(string Id, string Title, string Content);

internal sealed class SystemPromptCatalog(DesktopSettingsStore store) : ISystemPromptCatalog
{
    public IReadOnlyList<SystemPromptChoice> ReadSystemPrompts()
    {
        var settings = store.Read().Element;
        if (!settings.TryGetProperty("systemPrompts", out var items)) return [];
        if (items.ValueKind != JsonValueKind.Array) throw new InvalidDataException("System prompt catalog is invalid.");
        var result = items.EnumerateArray().Select(item => new SystemPromptChoice(
            item.GetProperty("id").GetString()!, item.GetProperty("title").GetString()!,
            item.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "")).ToArray();
        if (result.Any(item => string.IsNullOrWhiteSpace(item.Id)) || result.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new InvalidDataException("System prompt identities are invalid.");
        return result;
    }

    private static readonly string[] PromptFields = ["title", "content", "systemItems", "userItems", "assistantItems", "userPrependItems", "userPostpendItems"];

    private static JsonArray PromptCatalog(JsonObject settings) => settings["systemPrompts"] is { } value
        ? NativePromptArchive.Read(JsonSerializer.SerializeToElement(value)) : new JsonArray();

    public JsonObjectPayload ReadSystemPromptDefinition(string id)
    {
        var settings = JsonNode.Parse(store.Read().Json)!.AsObject();
        return new((PromptCatalog(settings).OfType<JsonObject>().SingleOrDefault(item => item["id"]!.GetValue<string>() == id)
            ?? throw new InvalidOperationException("System prompt is no longer available.")).ToJsonString());
    }

    // Check first to avoid writing to disk on every launch. Re-evaluate the latest durable
    // settings under the store lock so a concurrent edit or deletion always wins.
    public void InitializeDefaultSystemPrompt()
    {
        if (BuiltInSystemPrompt.Initialize(JsonNode.Parse(store.Read().Json)!.AsObject()))
            store.Update(settings => BuiltInSystemPrompt.Initialize(settings));
    }

    public void SetDefaultSystemPrompt(string id)
    {
        store.Update(settings =>
        {
            if (!PromptCatalog(settings).OfType<JsonObject>().Any(item => item["id"]!.GetValue<string>() == id))
                throw new InvalidOperationException("System prompt is no longer available.");
            settings["activeSystemPromptId"] = id;
        });
    }

    public void SaveSystemPromptDefinition(JsonObjectPayload definition, JsonObjectPayload? expected = null)
    {
        var desired = JsonNode.Parse(definition.Json)!.AsObject();
        _ = NativePromptArchive.Read(JsonSerializer.SerializeToElement(new JsonArray(desired.DeepClone())));
        if (string.IsNullOrWhiteSpace(desired["title"]!.GetValue<string>())) throw new ArgumentException("A title is required.");
        string id = desired["id"]!.GetValue<string>();
        foreach (string field in new[] { "userItems", "assistantItems" }) NormalizePromptItems(desired[field]!.AsArray());
        store.Update(settings =>
        {
            var current = PromptCatalog(settings);
            var existing = current.OfType<JsonObject>().SingleOrDefault(item => item["id"]!.GetValue<string>() == id);
            if (expected is null)
            {
                if (existing is not null) throw new InvalidOperationException("A system prompt with this identity already exists.");
                BuiltInSystemPrompt.AcceptEdit(desired);
                current.Add(desired.DeepClone());
                if (settings["activeSystemPromptId"] is null) settings["activeSystemPromptId"] = id;
            }
            else
            {
                if (existing is null || !JsonNode.DeepEquals(existing, JsonNode.Parse(expected.Json)))
                    throw new InvalidOperationException("System prompt changed while the editor was open. Reopen it before saving.");
                foreach (string field in PromptFields) existing[field] = desired[field]?.DeepClone();
                if (!JsonNode.DeepEquals(existing, JsonNode.Parse(expected.Json))) BuiltInSystemPrompt.AcceptEdit(existing);
            }
            settings["systemPrompts"] = current;
        });
    }

    public void DeleteSystemPrompt(string id, JsonObjectPayload expected)
    {
        store.Update(settings =>
        {
            var current = PromptCatalog(settings);
            var target = current.OfType<JsonObject>().SingleOrDefault(item => item["id"]!.GetValue<string>() == id);
            if (target is null || !JsonNode.DeepEquals(target, JsonNode.Parse(expected.Json)))
                throw new InvalidOperationException("System prompt changed before deletion. Reopen the list and try again.");
            current.Remove(target);
            if (settings["activeSystemPromptId"]?.GetValue<string>() == id)
                settings["activeSystemPromptId"] = current.FirstOrDefault()?["id"]?.DeepClone();
            settings["systemPrompts"] = current;
        });
    }

    public static JsonObjectPayload CreateSystemPromptDraft(JsonObjectPayload? source = null, bool duplicate = false,
        bool builtIn = false, string? language = null)
    {
        var draft = source is null ? builtIn ? BuiltInSystemPrompt.Create(language) : new JsonObject
            { ["id"] = Guid.NewGuid().ToString(), ["title"] = "", ["content"] = "" } : JsonNode.Parse(source.Json)!.AsObject();
        if (source is not null) _ = NativePromptArchive.Read(JsonSerializer.SerializeToElement(new JsonArray(draft.DeepClone())));
        if (duplicate)
        {
            draft["id"] = Guid.NewGuid().ToString(); draft["title"] = draft["title"]!.GetValue<string>() + " Copy";
        }
        var system = draft["systemItems"] as JsonArray;
        if (system is null || system.Count == 0)
            draft["systemItems"] = new JsonArray(string.IsNullOrEmpty(draft["content"]?.GetValue<string>()) ? [] : [PromptItem("CUSTOM", draft["content"]!.GetValue<string>())]);
        if (draft["userItems"] is not JsonArray user || user.Count == 0)
        {
            var combined = new JsonArray();
            foreach (var item in draft["userPrependItems"] as JsonArray ?? []) combined.Add(item?.DeepClone());
            combined.Add(PromptItem("PREDEFINED", "prompt"));
            foreach (var item in draft["userPostpendItems"] as JsonArray ?? []) combined.Add(item?.DeepClone());
            draft["userItems"] = combined;
        }
        draft["assistantItems"] ??= new JsonArray();
        foreach (string field in new[] { "systemItems", "userItems", "assistantItems" })
        {
            var items = draft[field]!.AsArray();
            if (field != "systemItems") NormalizePromptItems(items);
            foreach (var item in items.OfType<JsonObject>())
                if (duplicate || item["id"] is null) item["id"] = Guid.NewGuid().ToString();
        }
        draft["content"] = ""; draft["userPrependItems"] = new JsonArray(); draft["userPostpendItems"] = new JsonArray();
        return new(draft.ToJsonString());
    }

    private static JsonObject PromptItem(string type, string value) => new() { ["id"] = Guid.NewGuid().ToString(), ["type"] = type, ["value"] = value };
    private static void NormalizePromptItems(JsonArray items)
    {
        bool found = false;
        foreach (var item in items.OfType<JsonObject>().ToArray())
            if (item["type"]?.GetValue<string>() == "PREDEFINED" && item["value"]?.GetValue<string>() == "prompt")
            {
                if (found) items.Remove(item);
                found = true;
            }
        if (!found) items.Add(PromptItem("PREDEFINED", "prompt"));
    }
}
