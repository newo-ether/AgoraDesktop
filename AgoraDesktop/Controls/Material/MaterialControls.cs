using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal static class MaterialControls
{
    public static Button IconButton(string? name, string label, Control icon, double size)
    {
        var button = new MaterialButton { Name = name, Width = size, Height = size, MinWidth = 0, MinHeight = 0,
            Padding = default, CornerRadius = new CornerRadius(size / 2), Content = icon };
        AutomationProperties.SetName(button, label);
        return button;
    }

    public static Button BackButton(string name, Action back)
    {
        var icon = new MaterialIcon { Data = StreamGeometry.Parse("M19 11 H7.83 L12.71 6.12 C13.1 5.73 13.1 5.09 12.71 4.7 C12.32 4.31 11.69 4.31 11.3 4.7 L4.71 11.29 C4.32 11.68 4.32 12.31 4.71 12.7 L11.3 19.29 C11.69 19.68 12.32 19.68 12.71 19.29 C13.1 18.9 13.1 18.27 12.71 17.88 L7.83 13 H19 C19.55 13 20 12.55 20 12 C20 11.45 19.55 11 19 11 z"), Width = 24, Height = 24 };
        var button = IconButton(name, UiText.Get("Back"), icon, 40);
        button.Bind(Button.BackgroundProperty, button.GetResourceObservable("Tonal6"));
        button.Click += (_, _) => back();
        return button;
    }

    // A single accessible toggle owns both the row and its visual indicator.
    // Read back after saving so a rejected or cancelled change cannot stick.
    public static void BindSwitch(ToggleButton button, Func<bool> read, Func<Task> change)
    {
        bool busy = false;
        button.IsChecked = read();
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (busy || !button.IsEffectivelyEnabled) { button.IsChecked = read(); return; }
            busy = true;
            try { await change(); }
            finally { busy = false; button.IsChecked = read(); }
        };
    }

    public static ToggleButton Switch(string name, string label, bool initial, Func<bool, Task<bool>> save, bool fullSize)
    {
        var mark = new MaterialSwitch(fullSize);
        var button = new ToggleButton { Name = name, Classes = { "materialSwitch" }, Padding = default,
            Content = mark, MinHeight = 32, CornerRadius = new CornerRadius(16), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, label);
        bool value = initial;
        BindSwitch(button, () => value, async () =>
        {
            bool next = !value;
            if (await save(next)) value = next;
        });
        return button;
    }

    internal static Button DialogAction(string text, string? name = null)
    {
        text = UiText.Get(text);
        var button = new MaterialButton { Name = name, Classes = { "textAction", "pageDialogAction" },
            Content = new TextBlock { Text = text, FontSize = 13, LineHeight = 18,
                FontWeight = FontWeight.Medium, LetterSpacing = .1 } };
        AutomationProperties.SetName(button, text);
        return button;
    }

    internal static TextBox TextField(string name, string? value = null, bool multi = false, bool secret = false)
        => new MaterialTextField { Name = name, Text = value ?? "",
            PasswordChar = secret ? '●' : '\0', AcceptsReturn = multi,
            TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MinHeight = multi ? 104 : 56, MaxHeight = multi ? 240 : 56, FontSize = 16,
            VerticalContentAlignment = multi ? VerticalAlignment.Top : VerticalAlignment.Center };
}
