using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal static partial class BuiltInSystemPrompt
{
    // The two shipped desktop defaults and Android DefaultSystemPrompt historical factories.
    // SHA-256 covers all five ordered item arrays including their boundaries. Only IDs vary.
    private static readonly HashSet<string> Historical = new(StringComparer.Ordinal)
    {
        "5b14a3dd7e17f2298c553f6274acac0bfa682cb5b299eb531e74f769db41fa11", // ae02928
        "7a8f2364c4c7f2ae5b54a201bdd2ddaab4586cfe071178eb1f0b1f6bb7cf14a6", // f04db76
        "03c286182629e496c625d3486f4120bb80a4317b0403b54b8e170c0af65a4af7", // previousVersionForMigration
        "e3f332bfed8c354a6e098899358f28e03603abd7412b1fae9b31a952305749cc", // versionBeforeAudioMediaGuidanceForMigration
        "ee5edb26faeea3a9fee3f10e4ebc36f79d820b868c87e020bc9c43b3b93e8753", // versionBeforeHtmlFileEmbedGuidanceForMigration
        "6757e4fcad7e7e9a9782d893833f1f6c3248a134d769addaee645228085f5136", // versionBeforeHtmlModesGuidanceForMigration
        "912591532aaf849488f998ec56e9214bca9104c56a269abf56d0defd3fed65fe", // versionBeforeHtmlPreviewForMigration
        "ce5c0fe13e977d9b9e74e3c3e9ba1303f7b3478ecf89368e4bc640f741e3fc82", // versionBeforeMathRuleForMigration
        "37d283181ae480bce68f3ba46eb33fb8577f83b287067a6ade8ceb6a38baa17c", // versionBeforeMediaGuidanceForMigration
        "0517b015936449da565b2454e7d1554d05365bc0742c5387c69edacfcc548ad3", // versionBeforeMemoryCatalog
        "a845031bb68df41f4bfb81df6ae1d1dc4f810dd9c60eab6d97a737f9e0dd358c", // versionBeforeToolGuidesForMigration
        "75e5f39d984d35a84908cfd4bf944028991daad52d3e01c890570af18f59ccef", // versionBeforeToolRenameForMigration
        "effe50f430c6be179613ad4564592b2c7f664c32b87281a4766b5d4b23723f22", // versionWithSeparateHtmlPreviewForMigration
        "e68073a7bdd394e4f1a7a1890b7bed10ed12019c989bf2a36aab29c670c81491", // versionWithToolGuidesForMigration
    };

    private const string Marker = "builtInMigrationVersion";

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Older(JsonObject prompt) => !prompt.ContainsKey(Marker) ||
        prompt[Marker] is JsonValue value && value.TryGetValue<int>(out int version) && version is >= 0 and < Version;

    internal static void AcceptEdit(JsonObject prompt)
    {
        if (Older(prompt)) prompt[Marker] = Version;
    }

    internal static bool Initialize(JsonObject settings)
    {
        string? language = Text(settings["appLanguage"]);
        if (!settings.ContainsKey("systemPrompts"))
        {
            if (settings.ContainsKey("activeSystemPromptId")) return false;
            var first = Create(language);
            settings["systemPrompts"] = new JsonArray(first);
            settings["activeSystemPromptId"] = first["id"]!.DeepClone();
            return true;
        }
        if (settings["systemPrompts"] is not JsonArray { Count: > 0 } prompts) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in prompts)
            if (node is not JsonObject entry || Text(entry["id"]) is not { Length: > 0 } id || !ids.Add(id)) return false;

        bool changed = false;
        foreach (var prompt in prompts.OfType<JsonObject>())
        {
            if (!Older(prompt) || !IsHistorical(prompt)) continue;
            var current = Create(language);
            foreach (string field in new[] { "systemItems", "userItems", "assistantItems" })
            {
                var items = current[field]!.AsArray();
                if (prompt[field] is JsonArray previous && previous.Count == items.Count)
                    for (int i = 0; i < items.Count; i++)
                        if (previous[i]!["id"] is { } id) items[i]!["id"] = id.DeepClone();
                prompt[field] = items.DeepClone();
            }
            prompt.Remove("userPrependItems");
            prompt.Remove("userPostpendItems");
            prompt[Marker] = Version;
            if (Text(prompt["title"]) is "Default" or "default" ||
                Text(prompt["title"]) == "默认" && Text(current["title"]) == "預設")
                prompt["title"] = current["title"]!.DeepClone();
            changed = true;
        }
        return changed;
    }

    private static bool IsHistorical(JsonObject prompt)
    {
        if (Text(prompt["title"]) is not ("Default" or "default" or "默认" or "預設" or "デフォルト" or "기본"
            or "Standard" or "Predeterminado" or "Par défaut" or "Domyślny" or "Padrão" or "По умолчанию" or "افتراضي") ||
            prompt.ContainsKey("content") && Text(prompt["content"]) != "") return false;

        var canonical = new StringBuilder();
        foreach (string field in new[] { "systemItems", "userItems", "assistantItems", "userPrependItems", "userPostpendItems" })
        {
            if (prompt.ContainsKey(field) && prompt[field] is not JsonArray) return false;
            foreach (var node in prompt[field] as JsonArray ?? [])
            {
                if (node is not JsonObject item || item.Any(p => p.Key is not ("type" or "value" or "id")) ||
                    item.ContainsKey("id") && Text(item["id"]) == null ||
                    Text(item["type"]) is not { } type || type is not ("CUSTOM" or "PREDEFINED") ||
                    Text(item["value"]) is not { } value || value.Contains('\0')) return false;
                canonical.Append(type).Append('\0').Append(value).Append('\0');
            }
            canonical.Append('\0');
        }
        return Historical.Contains(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))));
    }
}
