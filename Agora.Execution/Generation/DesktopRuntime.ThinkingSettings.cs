using System.Globalization;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopThinkingOptions(bool Enabled = true, string Effort = "medium", bool BudgetEnabled = false,
    int BudgetTokens = 4096, bool ServiceTierEnabled = false, string ServiceTier = "auto")
{
    public const string PersistentEffort = "persistent";
    public static readonly string[] Efforts = ["minimal", "low", "medium", "high", "xhigh", "max"];
    public static readonly int[] BudgetPresets = [1024, 2048, 4096, 8192, 16384, 32768];
    public static readonly string[] ServiceTiers = ["auto", "default", "flex", "fast", "ultrafast"];
    private static readonly HashSet<string> FlexModels =
    [
        "gpt-6-astra", "gpt-6-sol", "gpt-6-luna",
        "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna",
        "gpt-5.5", "gpt-5.5-pro",
        "gpt-5.4", "gpt-5.4-mini", "gpt-5.4-nano", "gpt-5.4-pro",
        "gpt-5.2", "gpt-5.1", "gpt-5", "gpt-5-mini", "gpt-5-nano",
        "o3", "o4-mini"
    ];
    private static readonly HashSet<string> FastModels =
    [
        "gpt-6-astra", "gpt-6-sol", "gpt-6-luna",
        "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna",
        "gpt-5.5", "gpt-5.4", "gpt-5.4-mini",
        "gpt-5.2", "gpt-5.1", "gpt-5", "gpt-5-mini",
        "gpt-4.1", "gpt-4.1-mini", "gpt-4.1-nano",
        "gpt-4o", "gpt-4o-2024-05-13", "gpt-4o-mini",
        "o3", "o4-mini", "gpt-5.3-codex"
    ];
    private static readonly HashSet<string> StandardOnlyModels =
    [
        "gpt-5.2-pro", "gpt-5-pro", "o1", "o1-pro", "o3-pro", "o3-mini",
        "gpt-4-turbo-2024-04-09", "gpt-4-0613", "gpt-3.5-turbo",
        "gpt-3.5-turbo-0125", "gpt-3.5-turbo-1106", "gpt-3.5-turbo-instruct",
        "davinci-002", "babbage-002"
    ];
    private const string UltrafastModel = "gpt-5.6-sol";

    // Android OpenAiServiceTiers.availableTiers: a relay's model id is not proof of
    // official model-tier availability, so anything unrecognised keeps every tier.
    public static string[] AvailableServiceTiers(string? modelId, bool officialProvider)
    {
        if (!officialProvider) return ServiceTiers;
        string model = modelId?.Trim().ToLowerInvariant() ?? "";
        if (model.Length == 0 || !(FlexModels.Contains(model) || FastModels.Contains(model) ||
            StandardOnlyModels.Contains(model))) return ServiceTiers;
        return ServiceTiers.Where(tier => tier switch
        {
            "flex" => FlexModels.Contains(model),
            "fast" => FastModels.Contains(model),
            "ultrafast" => model == UltrafastModel,
            _ => true
        }).ToArray();
    }

    internal static string NormalizeEffort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none" => "none", "min" or "minimal" => "minimal", "low" or "quick" or "fast" => "low",
        "medium" or "balanced" or "balance" => "medium",
        "high" or "deep" => "high", "xhigh" or "x-high" or "extra-high" or "extreme" => "xhigh",
        "max" or "maximum" => "max", PersistentEffort => PersistentEffort, _ => "medium"
    };
    internal static string NormalizeTier(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "scale" => "default", "priority" => "fast", "default" => "default", "flex" => "flex",
        "fast" => "fast", "ultrafast" => "ultrafast", _ => "auto"
    };
}

public sealed partial class DesktopRuntime
{
    public DesktopThinkingOptions ReadThinkingOptions()
    {
        var settings = Settings.Read().Element;
        string? Text(string key) => settings.TryGetProperty(key, out var value) ? value.GetString() : null;
        string? raw = Text("thinkingLevel");
        int legacy = raw?.StartsWith("budget:", StringComparison.OrdinalIgnoreCase) == true &&
            int.TryParse(raw[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0 ? count : 0;
        return new(ReadSwitch("thinkingEnabled", true), DesktopThinkingOptions.NormalizeEffort(raw),
            ReadSwitch("thinkingBudgetEnabled", legacy > 0), SettingInt(settings, "thinkingBudgetTokens", legacy > 0 ? legacy : 4096, 1, int.MaxValue),
            ReadSwitch("openAiServiceTierEnabled", false), DesktopThinkingOptions.NormalizeTier(Text("openAiServiceTier")));
    }

    public void ConfigureThinking(DesktopThinkingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DesktopThinkingOptions.Efforts.Contains(options.Effort, StringComparer.Ordinal)
            && options.Effort is not ("none" or DesktopThinkingOptions.PersistentEffort))
            throw new ArgumentException("Unsupported thinking effort.", nameof(options));
        if (options.BudgetTokens < 1 || !DesktopThinkingOptions.ServiceTiers.Contains(options.ServiceTier, StringComparer.Ordinal))
            throw new ArgumentException("Unsupported thinking budget or service tier.", nameof(options));
        Settings.Update(settings =>
        {
            settings["thinkingEnabled"] = options.Enabled;
            settings["thinkingLevel"] = options.Effort;
            settings["thinkingBudgetEnabled"] = options.BudgetEnabled;
            settings["thinkingBudgetTokens"] = options.BudgetTokens;
            settings["openAiServiceTierEnabled"] = options.ServiceTierEnabled;
            settings["openAiServiceTier"] = options.ServiceTier;
        });
    }

    private void ApplyGenerationControls(OpenAiChatConfiguration configuration, JsonObject options, string? conversationId)
    {
        var settings = Settings.Read().Element;
        bool configured = new[] { "thinkingEnabled", "thinkingLevel", "thinkingBudgetEnabled", "thinkingBudgetTokens" }
            .Any(key => settings.TryGetProperty(key, out _));
        var overrides = conversationId is null ? new JsonObject() : ChatSettings(conversationId);
        configuration.ApplyGenerationControls(options, ChatThinking(overrides), configured ||
            overrides.Any(pair => pair.Key.StartsWith("thinking", StringComparison.Ordinal)));
    }
}
