using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// Keep Avalonia's native keyboard, automation peers and template keys for every variant.
public class MaterialButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    public MaterialButton() => Classes.Add("preview");
}

internal abstract class MaterialTextFieldBase : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    protected MaterialTextFieldBase()
    {
        TemplateApplied += (_, args) =>
        {
            var scroll = args.NameScope.Find<ScrollViewer>("PART_ScrollViewer") ??
                this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (scroll != null)
                SmoothScroll.Attach(scroll, () => (TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true);
        };
    }
}

internal sealed class MaterialTextField : MaterialTextFieldBase
{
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
    internal void AnimateMark(bool selected)
    {
        TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find("ChoiceCheck") is not WebIcon mark ||
                e.NameScope.Find("ChoiceBox") is not Border box) return;
            var clip = new Avalonia.Media.RectangleGeometry();
            mark.Clip = clip;
            mark.IsVisible = true;
            var fill = new Avalonia.Media.SolidColorBrush();
            box.Background = fill;
            void Draw(double t)
            {
                double fraction = selected ? t : 1 - t;
                clip.Rect = new Rect(0, 0, mark.Width * fraction, mark.Height);
                if (this.TryFindResource("Primary", out var brush) && brush is Avalonia.Media.ISolidColorBrush primary)
                    fill.Color = primary.Color;
                fill.Opacity = fraction;
            }
            Draw(0);
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            FrameTimer? timer = null;
            timer = new FrameTimer(this, () =>
            {
                var t = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds / 120);
                Draw(t);
                if (t < 1) return;
                timer!.Stop();
                mark.Clip = null;
                mark.ClearValue(IsVisibleProperty);
                box.ClearValue(Border.BackgroundProperty);
            });
            timer.Start();
        };
    }

    public MaterialCheckBox(bool compact = true)
    {
        if (compact) Classes.Add("interactionChoice");
    }
}

internal sealed class MaterialPlainTextField : MaterialTextFieldBase
{
    public MaterialPlainTextField() => Classes.Add("preview");
}

internal sealed class MaterialSearchField : Border
{
    public TextBox Input { get; }

    public MaterialSearchField(string name, string text, string hint, bool fullSize = false,
        string clearLabel = "Clear Model Search")
    {
        Input = new MaterialPlainTextField { Name = name, Text = text, PlaceholderText = UiText.Get(hint),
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
