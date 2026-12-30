using System.Text.Json;

namespace Agora.Storage;

// Read a consistent set of related flags at render time. Keep legacy values
// and fallbacks, including the exact opt-in for malformed auto-expansion flags.
public sealed class WindowPreferences(DesktopSettingsStore settings)
{
    public bool ReducedMotion => settings.Read().Element.TryGetProperty("reduceMotion", out var reduce)
        && reduce.ValueKind == JsonValueKind.True;

    public (bool DrawerPinned, bool Blur) ReadLayout()
    {
        var value = settings.Read().Element;
        return (!value.TryGetProperty("drawerPinned", out var pinned) || pinned.GetBoolean(),
            !value.TryGetProperty("blurEffectsEnabled", out var blur) || blur.ValueKind == JsonValueKind.True);
    }

    public void PinDrawer(bool pinned) => settings.Update(value => value["drawerPinned"] = pinned);

    public (string Thinking, string Tools, bool AutoExpand) ReadMessageDisplay()
    {
        var value = settings.Read().Element;
        string Choice(string key) => value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? "" : "";
        return (Choice("thinkingSegmentDisplayMode"), Choice("toolCallDisplayMode"),
            !value.TryGetProperty("autoExpandActiveGroup", out var auto) || auto.ValueKind == JsonValueKind.True);
    }

    public SettingToggle Replies => settings.ReplyNotifications();
    public SettingToggle Tasks => settings.TaskNotifications();
}
