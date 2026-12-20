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
    private bool? _initialAnimation;
    private FrameTimer? _clock;
    private Action<bool>? _animate;
    internal void AnimateMark(bool selected) => _initialAnimation = selected;

    public MaterialCheckBox(bool compact = true, bool reduced = false)
    {
        if (compact) Classes.Add("interactionChoice");
        if (reduced) return;
        IsCheckedChanged += (_, _) => _animate?.Invoke(IsChecked == true);
        DetachedFromVisualTree += (_, _) => _finish?.Invoke();
        TemplateApplied += (_, e) =>
        {
            _finish?.Invoke();
            _animate = null;
            _finish = null;
            if (e.NameScope.Find("ChoiceCheck") is not WebIcon mark ||
                (e.NameScope.Find("ChoiceBox") ?? e.NameScope.Find("ChoiceMark")) is not Border box) return;
            var clip = new RectangleGeometry();
            var fill = new SolidColorBrush();
            double progress = IsChecked == true ? 1 : 0;
            _finish = () =>
            {
                if (_clock is null) return;
                _clock.Stop();
                _clock = null;
                mark.Clip = null;
                mark.ClearValue(IsVisibleProperty);
                box.ClearValue(Border.BackgroundProperty);
                progress = IsChecked == true ? 1 : 0;
            };
            _animate = selected =>
            {
                _clock?.Stop();
                mark.Clip = clip;
                mark.IsVisible = true;
                if (this.TryFindResource("Primary", out var brush) && brush is ISolidColorBrush primary)
                    fill.Color = primary.Color;
                box.Background = fill;
                double from = progress, target = selected ? 1 : 0;
                void Draw(double t)
                {
                    progress = from + (target - from) * t;
                    clip.Rect = new Rect(0, 0, mark.Width * progress, mark.Height);
                    fill.Opacity = progress;
                }
                Draw(0);
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                _clock = new FrameTimer(this, () =>
                {
                    var t = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds / 120);
                    Draw(t);
                    if (t >= 1) _finish();
                });
                _clock.Start();
            };
            if (_initialAnimation is bool selected)
            {
                _initialAnimation = null;
                progress = selected ? 0 : 1;
                _animate(selected);
            }
        };
    }
    private Action? _finish;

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
