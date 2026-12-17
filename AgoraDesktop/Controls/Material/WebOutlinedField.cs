using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// The label is painted over the outline, so focus changes never move the text or resize the field.
internal sealed class WebOutlinedField : Grid
{
    private readonly Border outline;
    private readonly TextBlock caption;
    private readonly Control field;
    private bool expanded;
    private bool invalid;

    public WebOutlinedField(string label, Control field, bool floating = false, double labelInset = 12)
    {
        this.field = field;
        Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetName(field, label);
        outline = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), IsHitTestVisible = false };
        MinHeight = field.MinHeight;
        if (field is not Button)
        {
            field.MinHeight = Math.Max(0, field.MinHeight - 2);
            if (double.IsFinite(field.MaxHeight)) field.MaxHeight = Math.Max(field.MinHeight, field.MaxHeight - 2);
            field.Margin = new Thickness(1);
        }
        caption = new TextBlock { Text = label, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Padding = new Thickness(4, 0) };
        var notch = new Border { IsVisible = label.Length != 0, Child = caption, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, -8, 0, 0), IsHitTestVisible = false, ZIndex = 1 };
        notch.Bind(BackgroundProperty, this.GetResourceObservable(field.Name == "PromptTitle" ? "Surface" : "SurfaceContainer"));
        Children.Add(field); Children.Add(outline); Children.Add(notch);
        var box = field as TextBox ?? (field as Grid)?.Children.OfType<TextBox>().FirstOrDefault();
        if (box is not null) box.BorderThickness = default;
        if (floating && box is not null)
        {
            void UpdateLabel()
            {
                bool up = box.IsKeyboardFocusWithin || !string.IsNullOrEmpty(box.Text);
                notch.VerticalAlignment = up ? VerticalAlignment.Top : VerticalAlignment.Center;
                notch.Margin = new Thickness(up ? 12 : labelInset, up ? -8 : 0, 0, 0);
                caption.FontSize = up ? 12 : 16;
                caption.LineHeight = up ? 16 : 24;
            }
            box.TextChanging += (_, _) => UpdateLabel();
            box.PropertyChanged += (_, args) => { if (args.Property == IsKeyboardFocusWithinProperty) UpdateLabel(); };
            UpdateLabel();
        }
        field.PropertyChanged += (_, args) => { if (args.Property == IsKeyboardFocusWithinProperty || args.Property == IsEnabledProperty) Refresh(); };
        Refresh();
    }
    public void SetError(bool value)
    {
        if (invalid == value) return;
        invalid = value;
        Refresh();
    }
    public void SetExpanded(bool value) { expanded = value; Refresh(); }
    private void Refresh()
    {
        bool disabled = !field.IsEnabled;
        bool focused = !disabled && (expanded || field.IsKeyboardFocusWithin);
        outline.BorderThickness = new Thickness(focused ? 2 : 1);
        outline.Bind(Border.BorderBrushProperty, this.GetResourceObservable(disabled ? "DisabledFill" : invalid ? "Error" : focused ? "Primary" : "Outline"));
        caption.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(disabled ? "DisabledInk" : invalid ? "Error" : focused ? "Primary" : "Muted"));
    }
}
