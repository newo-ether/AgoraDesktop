using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class MaterialFields
{
    internal static TextBlock FieldHeading(string label) => new()
    {
        Text = Get(label), FontSize = 16, LineHeight = 20, LetterSpacing = .5, FontWeight = FontWeight.Medium,
        TextWrapping = TextWrapping.Wrap
    };

    internal static Border FieldGroup(string name, string icon, Control content, double iconTop = 0)
    {
        var leading = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(icon),
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, iconTop, 0, 0) };
        leading.Bind(MaterialIcon.ForegroundProperty, leading.GetResourceObservable("Primary"));
        Grid.SetColumn(content, 2);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*"), Children = { leading, content } };
        var row = new Border { Name = name, Child = grid, Padding = new Thickness(16) };
        row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        return row;
    }

    internal static StackPanel LabeledInput(string label, TextBox input, bool secret = false)
    {
        var outline = Outlined(input, secret: secret);
        AutomationProperties.SetName(input, Get(label));
        return new StackPanel { Spacing = 8, Children = { FieldHeading(label), outline } };
    }

    internal static TextBox Input(string name, string? initial = null, string? hint = null)
    {
        var box = new MaterialTextField
        {
            Name = name, Text = initial ?? "", PlaceholderText = hint, MinHeight = 56, MaxHeight = 56, Padding = new Thickness(15, 0), FontSize = 13, LetterSpacing = .25,
            TextWrapping = TextWrapping.NoWrap, VerticalContentAlignment = VerticalAlignment.Center
        };
        box.Bind(TextBox.ForegroundProperty, box.GetResourceObservable("Muted"));
        box.Bind(TextBox.PlaceholderForegroundProperty, box.GetResourceObservable("Muted"));
        return box;
    }

    internal static MaterialOutlinedField Outlined(TextBox input, string caption = "", bool secret = false)
    {
        if (!secret) return new MaterialOutlinedField(caption, input, floating: caption.Length > 0) { Margin = default };
        var icon = SettingsControls.Glyph(RoundedIcons.Visibility);
        var eye = MaterialControls.IconButton(input.Name + "Visibility", Get("Show Value"), icon, 40);
        eye.HorizontalAlignment = HorizontalAlignment.Center;
        eye.VerticalAlignment = VerticalAlignment.Center;
        input.PasswordChar = '\u2022';
        input.MinHeight = 0; input.MaxHeight = 54; input.Padding = new Thickness(15, 0, 4, 0);
        input.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.PasswordCharProperty) return;
            bool value = input.PasswordChar == '\0';
            icon.Data = StreamGeometry.Parse(value ? RoundedIcons.VisibilityOff : RoundedIcons.Visibility);
            AutomationProperties.SetName(eye, Get(value ? "Hide Value" : "Show Value"));
        };
        eye.Click += (_, e) =>
        {
            e.Handled = true;
            input.PasswordChar = input.PasswordChar == '\0' ? '\u2022' : '\0';
        };
        input.DetachedFromVisualTree += (_, _) => input.PasswordChar = '\u2022';
        Grid.SetColumn(eye, 1);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,48"), MinHeight = 56, Children = { input, eye } };
        var field = new MaterialOutlinedField(caption, layout, floating: caption.Length > 0) { Margin = default };
        if (caption.Length > 0) AutomationProperties.SetName(input, caption);
        return field;
    }

    internal static Control Row(string name, string icon, string label, Control content, double gap = 8)
    {
        var row = DesktopSettingsPage.IconFieldRow(name, icon, label, content, gap);
        if (content is MaterialOutlinedField field && field.Children[0] is TextBox input)
            AutomationProperties.SetName(input, Get(label));
        return row;
    }
}
