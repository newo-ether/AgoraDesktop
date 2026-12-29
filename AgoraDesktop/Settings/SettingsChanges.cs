using System;
using Agora.Storage;
using Avalonia.Controls.Primitives;

namespace AgoraDesktop;

internal static class SettingsChanges
{
    // Use the editor's existing error path for a concurrent replacement,
    // including retaining drafts where the editor supports retry.
    public static void Save<T>(this SettingValue<T> field, T expected, T next)
    {
        if (!field.TrySet(expected, next))
            throw new InvalidOperationException(UiText.Get("Failed to submit. Please try again."));
    }

    public static void Save<T>(this SettingValue<T> field, ref T current, T next)
    {
        if (!field.TrySet(current, next))
        {
            current = field.Read();
            throw new InvalidOperationException(UiText.Get("Failed to submit. Please try again."));
        }
        current = next;
    }

    public static ToggleButton Switch(string name, string title, string summary, string icon, SettingToggle field,
        ISettingsSurface surface, DesktopSettingsPage page, Action? changed = null, bool independentSwitch = false)
    {
        SettingToggle.State displayed = default;
        ToggleButton? row = null;
        // BindSwitch calls Read on mount and after each accepted or rejected click.
        bool Read() => (displayed = field.Read()).Enabled;
        void Change()
        {
            if (row?.IsLoaded != true || !surface.IsCurrent(page)) return;
            try
            {
                if (!field.TryChange(displayed))
                    surface.Notice(UiText.Get("Failed to submit. Please try again."));
                changed?.Invoke();
            }
            catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
        }
        row = DesktopSettingsPage.Switch(name, title, summary, icon, Read, Change, independentSwitch);
        return row;
    }
}
