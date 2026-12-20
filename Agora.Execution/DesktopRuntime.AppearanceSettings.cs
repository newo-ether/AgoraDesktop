using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed record DesktopAppearanceOptions(string ThemeMode = "FOLLOW_DEVICE", bool Amoled = false, string ColorScheme = "FOREST",
    string SchemeStyle = "TONAL_SPOT", bool Blur = true, bool ReduceMotion = false, bool StickToBottom = true,
    bool AutoWrapCodeBlocks = true, string ToolDisplay = "grouped_timeline", string ThinkingDisplay = "card", bool AutoExpand = true,
    bool ParseInlineDollarMath = false, int CodeBlockFontSizeSp = 14);

public sealed partial class DesktopRuntime
{
    public static IReadOnlyList<string> AppearancePresets { get; } = Array.AsReadOnly(new[] { "MIDNIGHT", "NORDIC", "FOREST", "SUNSET", "ROSE", "LAVENDER", "SLATE", "OCEAN" });
    public static IReadOnlyList<string> AppearanceStyles { get; } = Array.AsReadOnly(new[] { "TONAL_SPOT", "EXPRESSIVE", "VIBRANT", "NEUTRAL" });

    public DesktopAppearanceOptions ReadAppearanceOptions()
    {
        var value = Settings.Read().Element;
        string Choice(string key, string fallback, params string[] valid) => value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
            valid.Contains(item.GetString(), StringComparer.Ordinal) ? item.GetString()! : fallback;
        bool Flag(string key, bool fallback) => value.TryGetProperty(key, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : fallback;
        return new(Choice("themeMode", "FOLLOW_DEVICE", "FOLLOW_DEVICE", "LIGHT", "DARK"), Flag("amoledEnabled", false),
            Choice("colorScheme", "FOREST", AppearancePresets.ToArray()), Choice("schemeStyle", "TONAL_SPOT", AppearanceStyles.ToArray()),
            Flag("blurEffectsEnabled", true), Flag("reduceMotion", false), Flag("stickToBottom", true), Flag("autoWrapCodeBlocks", true),
            Choice("toolCallDisplayMode", "grouped_timeline", "timeline", "grouped_timeline"),
            Choice("thinkingSegmentDisplayMode", "card", "card", "bottom_sheet"), Flag("autoExpandActiveGroup", true), Flag("parseInlineDollarMath", false),
            value.TryGetProperty("codeBlockFontSizeSp", out var size) && size.ValueKind == JsonValueKind.Number &&
                size.TryGetInt32(out int sp) ? Math.Clamp(sp, 10, 20) : 14);
    }

    internal event Action? AppearanceChanged;

    public void ConfigureAppearance(DesktopAppearanceOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.ThemeMode is not ("FOLLOW_DEVICE" or "LIGHT" or "DARK") || !AppearancePresets.Contains(value.ColorScheme, StringComparer.Ordinal) ||
            !AppearanceStyles.Contains(value.SchemeStyle, StringComparer.Ordinal) || value.ToolDisplay is not ("timeline" or "grouped_timeline") || value.CodeBlockFontSizeSp is < 10 or > 20 ||
            value.ThinkingDisplay is not ("card" or "bottom_sheet")) throw new ArgumentException("Unknown appearance choice.", nameof(value));
        Settings.Update(settings =>
        {
            settings["themeMode"] = value.ThemeMode; settings["amoledEnabled"] = value.Amoled;
            settings["colorScheme"] = value.ColorScheme; settings["schemeStyle"] = value.SchemeStyle;
            settings["blurEffectsEnabled"] = value.Blur; settings["reduceMotion"] = value.ReduceMotion;
            settings["stickToBottom"] = value.StickToBottom; settings["autoWrapCodeBlocks"] = value.AutoWrapCodeBlocks;
            settings["codeBlockFontSizeSp"] = value.CodeBlockFontSizeSp;
            settings["toolCallDisplayMode"] = value.ToolDisplay; settings["thinkingSegmentDisplayMode"] = value.ThinkingDisplay;
            settings["autoExpandActiveGroup"] = value.AutoExpand;
            settings["parseInlineDollarMath"] = value.ParseInlineDollarMath;
        });
        AppearanceChanged?.Invoke();
    }
}
