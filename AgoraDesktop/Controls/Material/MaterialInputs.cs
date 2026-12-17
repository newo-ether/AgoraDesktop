using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Keep Avalonia's native keyboard, automation peers and template keys for every variant.
public class MaterialButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    public MaterialButton() => Classes.Add("preview");
}

internal sealed class MaterialTextField : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);
    public MaterialTextField() => Classes.Add("materialField");
}

internal sealed class MaterialRadioButton : RadioButton
{
    protected override Type StyleKeyOverride => typeof(RadioButton);
    public MaterialRadioButton(bool compact = true)
    {
        if (compact) Classes.Add("interactionChoice");
    }
}

internal sealed class MaterialCheckBox : CheckBox
{
    protected override Type StyleKeyOverride => typeof(CheckBox);
    public MaterialCheckBox(bool compact = true)
    {
        if (compact) Classes.Add("interactionChoice");
    }
}

internal sealed class MaterialPlainTextField : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);
    public MaterialPlainTextField() => Classes.Add("preview");
}

internal sealed class MaterialSearchField : Border
{
    public TextBox Input { get; }

    public MaterialSearchField(string name, string text, string hint, bool fullSize = false,
        string clearLabel = "Clear Model Search")
    {
        Input = new TextBox { Name = name, Text = text, PlaceholderText = UiText.Get(hint),
            FontSize = fullSize ? 16 : 14, LetterSpacing = fullSize ? .5 : 0, BorderThickness = default,
            Background = Brushes.Transparent, Padding = default, MinHeight = fullSize ? 56 : 32, VerticalContentAlignment = VerticalAlignment.Center };
        Input.Bind(TextBox.PlaceholderForegroundProperty, Input.GetResourceObservable("Muted"));
        var icon = SettingsControls.Glyph(RoundedIcons.Search, fullSize ? 24 : 20);
        var clear = MaterialControls.IconButton(null, UiText.Get(clearLabel), SettingsControls.Glyph(RoundedIcons.Clear), fullSize ? 48 : 32);
        clear.VerticalAlignment = VerticalAlignment.Center;
        clear.IsVisible = text.Length > 0;
        clear.Click += (_, e) => { e.Handled = true; Input.Text = ""; };
        Input.TextChanged += (_, _) => clear.IsVisible = Input.Text?.Length > 0;
        Grid.SetColumn(Input, 2);
        Grid.SetColumn(clear, 3);
        Child = new Grid { ColumnDefinitions = new(fullSize ? "48,4,*,Auto" : "20,16,*,Auto"), Children = { icon, Input, clear } };
        Padding = new Thickness(16, 10);
        CornerRadius = new(24);
        Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
    }
}
