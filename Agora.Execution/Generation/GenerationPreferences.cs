using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class GenerationPreferences(DesktopSettingsStore store, Func<string, bool, bool> readSwitch)
{
    internal static int SettingInt(JsonElement settings, string name, int fallback, int minimum, int maximum)
    {
        if (!settings.TryGetProperty(name, out var value)) return fallback;
        if (!value.TryGetInt32(out var number) || number < minimum || number > maximum)
            throw new InvalidDataException("Invalid numeric setting: " + name);
        return number;
    }

    private static string DeliveryKey(string type) => type is "image" or "video" or "pdf" or "file"
        ? "attachmentAsFile_" + type : throw new ArgumentOutOfRangeException(nameof(type));

    public bool AttachmentAsFile(string type) =>
        !store.Read().Element.TryGetProperty(DeliveryKey(type), out var value) || value.ValueKind == JsonValueKind.True;

    public void ConfigureAttachmentAsFile(string type, bool asFile) =>
        store.Update(root => root[DeliveryKey(type)] = asFile);

    // Device-local marker, deliberately not part of the portable settings format.
    internal const string CompactPromptMigration = "desktopCompactControlV1";
    internal void MigrateCompactPrompt()
    {
        var settings = store.Read().Element;
        if (settings.TryGetProperty(CompactPromptMigration, out var done) && done.ValueKind == JsonValueKind.True) return;
        if (!settings.TryGetProperty("contextCompactPrompt", out _) &&
            !(settings.TryGetProperty("portableSettings", out var portable) && portable.ValueKind == JsonValueKind.Object &&
              portable.TryGetProperty("contextCompactPrompt", out _))) return;
        // This upgrade intentionally replaces even a previously customized prompt, exactly once.
        store.Update(root =>
        {
            SaveCompactPrompt(root, CompactDefaults.Prompt);
            if (root["portableSettings"] is JsonObject mirror && mirror.ContainsKey("contextCompactPrompt"))
                mirror["contextCompactPrompt"] = CompactDefaults.Prompt;
        });
    }
    private static void SaveCompactPrompt(JsonObject settings, string prompt)
    {
        settings["contextCompactPrompt"] = prompt;
        settings[CompactPromptMigration] = true;
    }
    internal static string ReadCompactPrompt(JsonElement settings) =>
        settings.TryGetProperty("contextCompactPrompt", out var custom) && custom.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(custom.GetString()) ? custom.GetString()! : CompactDefaults.Prompt;
    public void SaveCompactDialog(string prompt, int retainCount, bool preserve, string? model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentOutOfRangeException.ThrowIfNegative(retainCount);
        store.Update(root =>
        {
            if (!preserve) root["contextCompactModel"] = model;
            root["contextCompactRetainCount"] = retainCount;
            SaveCompactPrompt(root, prompt);
        });
    }
    public DesktopContextOptions ReadContextOptions()
    {
        var settings = store.Read().Element;
        string? Text(string key) => settings.TryGetProperty(key, out var value) ? value.GetString() : null;
        bool Flag(string key, bool fallback) => settings.TryGetProperty(key, out var value) ? value.GetBoolean() : fallback;
        return new(GenerationDefaults(settings, null).ContextWindow ?? 262144, Flag("visualizeContextRollout", false),
            Flag("contextCompactEnabled", true), SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100),
            SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue), Flag("contextCompactPreserveSystemPrompt", true),
            Text("contextCompactModel"), ReadCompactPrompt(settings));
    }

    public void ConfigureContext(DesktopContextOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Window is < 4096 or > 1048576 || options.ThresholdPercent is < 50 or > 100 || options.RetainCount < 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Prompt);
        if (options.Model is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.Model);
        store.Update(settings =>
        {
            settings["contextTokenBudget"] = options.Window;
            settings["visualizeContextRollout"] = options.Visualize;
            settings["contextCompactEnabled"] = options.CompactEnabled;
            settings["contextCompactThresholdPercent"] = options.ThresholdPercent;
            settings["contextCompactRetainCount"] = options.RetainCount;
            settings["contextCompactPreserveSystemPrompt"] = options.PreserveSystemPrompt;
            settings["contextCompactModel"] = options.Model;
            SaveCompactPrompt(settings, options.Prompt);
        });
    }

    public DesktopThinkingOptions ReadThinkingOptions()
    {
        var settings = store.Read().Element;
        string? Text(string key) => settings.TryGetProperty(key, out var value) ? value.GetString() : null;
        string? raw = Text("thinkingLevel");
        int legacy = raw?.StartsWith("budget:", StringComparison.OrdinalIgnoreCase) == true &&
            int.TryParse(raw[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0 ? count : 0;
        return new(readSwitch("thinkingEnabled", true), DesktopThinkingOptions.NormalizeEffort(raw),
            readSwitch("thinkingBudgetEnabled", legacy > 0), SettingInt(settings, "thinkingBudgetTokens", legacy > 0 ? legacy : 4096, 1, int.MaxValue),
            readSwitch("openAiServiceTierEnabled", false), DesktopThinkingOptions.NormalizeTier(Text("openAiServiceTier")));
    }

    public void ConfigureThinking(DesktopThinkingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DesktopThinkingOptions.Efforts.Contains(options.Effort, StringComparer.Ordinal)
            && options.Effort is not ("none" or DesktopThinkingOptions.PersistentEffort))
            throw new ArgumentException("Unsupported thinking effort.", nameof(options));
        if (options.BudgetTokens < 1 || !DesktopThinkingOptions.ServiceTiers.Contains(options.ServiceTier, StringComparer.Ordinal))
            throw new ArgumentException("Unsupported thinking budget or service tier.", nameof(options));
        store.Update(settings =>
        {
            settings["thinkingEnabled"] = options.Enabled;
            settings["thinkingLevel"] = options.Effort;
            settings["thinkingBudgetEnabled"] = options.BudgetEnabled;
            settings["thinkingBudgetTokens"] = options.BudgetTokens;
            settings["openAiServiceTierEnabled"] = options.ServiceTierEnabled;
            settings["openAiServiceTier"] = options.ServiceTier;
        });
    }

    public void ConfigureGenerationDefault(string field, double? value)
    {
        if (!GenerationParameters.Fields.Contains(field, StringComparer.Ordinal) || field == "contextWindow")
            throw new ArgumentException("Unknown default generation parameter.", nameof(field));
        var parameter = new JsonObject { [field] = value };
        GenerationParameters.Read(JsonSerializer.SerializeToElement(parameter));
        store.Update(settings => settings["default" + char.ToUpperInvariant(field[0]) + field[1..]] =
            value is null ? null : field == "maxTokens" ? JsonValue.Create(checked((int)value.Value)) : JsonValue.Create(value.Value));
    }

    public int? ModelContextOverride(DesktopModelReference model) => ModelContextDefaults.Saved(store.Read().Element, model);

    public GenerationParameters ReadGenerationDefaults(DesktopModelReference? model = null) =>
        GenerationDefaults(store.Read().Element, model);

    private static GenerationParameters GenerationDefaults(JsonElement settings, DesktopModelReference? model)
    {
        var global = GenerationParameters.NormalizeContext(SettingInt(settings, "contextTokenBudget", 262144, int.MinValue, int.MaxValue));
        var defaults = new JsonObject { ["contextWindow"] = ModelContextDefaults.Resolve(settings, model, global) };
        foreach (string key in GenerationParameters.Fields.Where(key => key != "contextWindow"))
        {
            string name = "default" + char.ToUpperInvariant(key[0]) + key[1..];
            if (settings.TryGetProperty(name, out var value))
                defaults[key] = JsonNode.Parse(value.GetRawText());
        }
        return GenerationParameters.Read(JsonSerializer.SerializeToElement(defaults));
    }
}
