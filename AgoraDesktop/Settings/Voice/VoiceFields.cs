using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class VoiceFields
{
    internal static TextBlock DropdownValue()
    {
        var value = new TextBlock { FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        value.Bind(TextBlock.ForegroundProperty, value.GetResourceObservable("Primary"));
        return value;
    }

    public static Button VoiceDropdown(ISettingsSurface surface, DesktopSettingsPage page, string id, string title, string description, string icon, string selected,
        (string Id, string Label)[] choices, Action<string> apply)
    {
        string current = choices.FirstOrDefault(item => item.Id == selected).Label ?? selected;
        var value = DropdownValue();
        value.Text = Get(current);
        Button row = null!;
        row = Page.Row(id, Get(title), Get(description), icon,
            () => { if (surface.IsCurrent(page) && row.IsLoaded) surface.ShowMenu(row, choices.Select((item, index) => new MaterialMenuItem(id + index, Get(item.Label), "",
                () => { if (surface.IsCurrent(page) && row.IsLoaded) apply(item.Id); }, Selected: selected == item.Id)).ToArray()); }, value);
        return row;
    }

    public static (string Id, string Label)[] VoiceLanguages() =>
    [
        ("", "Auto"), ("zh", "中文"), ("en", "English"), ("yue", "粵語"), ("ja", "日本語"), ("ko", "한국어"),
        ("fr", "Français"), ("de", "Deutsch"), ("es", "Español"), ("ru", "Русский")
    ];
}
