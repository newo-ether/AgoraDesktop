using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record DesktopContextOptions(int Window = 262144, bool Visualize = false, bool CompactEnabled = true,
    int ThresholdPercent = 90, int RetainCount = DesktopContextOptions.DefaultRetainCount, bool PreserveSystemPrompt = true, string? Model = null,
    string Prompt = CompactDefaults.Prompt)
{
    public const int DefaultRetainCount = 0;
}

public sealed partial class DesktopRuntime
{
    // Device-local marker, deliberately not part of the portable settings format.
    private const string CompactPromptMigration = "desktopCompactControlV1";
    private void MigrateCompactPrompt()
    {
        var settings = Settings.Read().Element;
        if (settings.TryGetProperty(CompactPromptMigration, out var done) && done.ValueKind == JsonValueKind.True) return;
        if (!settings.TryGetProperty("contextCompactPrompt", out _) &&
            !(settings.TryGetProperty("portableSettings", out var portable) && portable.ValueKind == JsonValueKind.Object &&
              portable.TryGetProperty("contextCompactPrompt", out _))) return;
        // This upgrade intentionally replaces even a previously customized prompt, exactly once.
        Settings.Update(root =>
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
    private static string ReadCompactPrompt(JsonElement settings) =>
        settings.TryGetProperty("contextCompactPrompt", out var custom) && custom.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(custom.GetString()) ? custom.GetString()! : CompactDefaults.Prompt;
    public void SaveCompactDialog(string prompt, int retainCount, bool preserve, string? model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentOutOfRangeException.ThrowIfNegative(retainCount);
        Settings.Update(root =>
        {
            if (!preserve) root["contextCompactModel"] = model;
            root["contextCompactRetainCount"] = retainCount;
            SaveCompactPrompt(root, prompt);
        });
    }
    private bool CompactEnabledByDefaultOrSetting => ReadSwitch("contextCompactEnabled", true);

    public DesktopContextOptions ReadContextOptions()
    {
        var settings = Settings.Read().Element;
        string? Text(string key) => settings.TryGetProperty(key, out var value) ? value.GetString() : null;
        bool Flag(string key, bool fallback) => settings.TryGetProperty(key, out var value) ? value.GetBoolean() : fallback;
        return new(GenerationDefaults(settings, null).ContextWindow ?? 262144, Flag("visualizeContextRollout", false),
            Flag("contextCompactEnabled", true), SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100),
            SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue), Flag("contextCompactPreserveSystemPrompt", true),
            Text("contextCompactModel"), ReadCompactPrompt(settings));
    }

    public OpenAiChatConfiguration CompactConfiguration(OpenAiChatConfiguration conversation, string? model, bool preserve)
    {
        if (preserve || string.IsNullOrWhiteSpace(model) || model == conversation.Model) return conversation;
        // A model selected from another provider must use that provider's endpoint and credentials.
        return ReadChatModels(model).Configuration ?? throw new InvalidOperationException("Select an available model");
    }

    public void ConfigureContext(DesktopContextOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Window is < 4096 or > 1048576 || options.ThresholdPercent is < 50 or > 100 || options.RetainCount < 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Prompt);
        if (options.Model is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.Model);
        Settings.Update(settings =>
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
}
