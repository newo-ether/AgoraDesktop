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
    private bool CompactEnabledByDefaultOrSetting => ReadSwitch("contextCompactEnabled", true);

    public DesktopContextOptions ReadContextOptions()
    {
        var settings = Settings.Read().Element;
        string? Text(string key) => settings.TryGetProperty(key, out var value) ? value.GetString() : null;
        return new(ReadGenerationDefaults().ContextWindow ?? 262144, ReadSwitch("visualizeContextRollout", false),
            CompactEnabledByDefaultOrSetting, SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100),
            SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue), ReadSwitch("contextCompactPreserveSystemPrompt", true),
            Text("contextCompactModel"), Text("contextCompactPrompt") ?? new DesktopContextOptions().Prompt);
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
            settings["contextCompactPrompt"] = options.Prompt;
        });
    }
}
