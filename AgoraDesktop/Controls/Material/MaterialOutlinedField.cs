using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// The label is painted over the outline, so focus changes never move the text or resize the field.
internal sealed class MaterialOutlinedField : Grid
{
    private readonly Border outline;
    private readonly Border notch;
    private readonly TextBlock caption;
    private readonly Control field;
    private readonly double labelInset;
    private readonly bool labelTop;
    private IDisposable? outlineInk, captionInk;
    private (bool Disabled, bool Focused, bool Invalid)? lastState;
    private bool expanded;
    private bool invalid;
    private bool floating;
    private double labelProgress;
    private FrameTimer? labelMotion;

    public MaterialOutlinedField(string label, Control field, bool floating = false, double labelInset = 12, bool labelTop = false)
    {
        this.field = field;
        this.labelInset = labelInset;
        this.labelTop = labelTop;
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
        notch = new Border { IsVisible = label.Length != 0, Child = caption, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, -8, 0, 0), IsHitTestVisible = false, ZIndex = 1 };
        notch.Bind(BackgroundProperty, this.GetResourceObservable(field.Name == "PromptTitle" ? "Surface" : "SurfaceContainer"));
        var focusDuration = TimeSpan.FromMilliseconds(150);
        outline.Transitions = new Transitions
        {
            new BrushTransition { Property = Border.BorderBrushProperty, Duration = focusDuration },
            new ThicknessTransition { Property = Border.BorderThicknessProperty, Duration = focusDuration },
        };
        caption.Transitions = new Transitions
        {
            new BrushTransition { Property = TextBlock.ForegroundProperty, Duration = focusDuration },
        };
        Children.Add(field); Children.Add(outline); Children.Add(notch);
        var box = field as TextBox ?? (field as Grid)?.Children.OfType<TextBox>().FirstOrDefault();
        if (box is not null) box.BorderThickness = default;
        this.floating = floating && box is not null;
        if (floating && box is not null)
        {
            void UpdateLabel() => SetLabelUp(box.IsKeyboardFocusWithin || !string.IsNullOrEmpty(box.Text), true);
            box.TextChanging += (_, _) => UpdateLabel();
            box.PropertyChanged += (_, args) => { if (args.Property == IsKeyboardFocusWithinProperty) UpdateLabel(); };
            SetLabelUp(box.IsKeyboardFocusWithin || !string.IsNullOrEmpty(box.Text), false);
            // The resting label is vertically centred against the live field height, so a resize repaints it.
            SizeChanged += (_, _) => PaintLabel();
            DetachedFromVisualTree += (_, _) => labelMotion?.Stop();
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

    // Compose floats the outlined label between the placeholder position and the outline notch.
    // Progress 0 is the resting label, 1 the notched one; a frame timer eases between the two.
    private void SetLabelUp(bool up, bool animate)
    {
        labelMotion?.Stop();
        double to = up ? 1 : 0;
        bool reduced = (TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true;
        if (!animate || reduced || Math.Abs(labelProgress - to) < .001)
        {
            labelProgress = to;
            PaintLabel();
            return;
        }
        double from = labelProgress;
        var ease = MotionClock.Standard;
        long started = Stopwatch.GetTimestamp();
        labelMotion = new FrameTimer(this, () =>
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 200);
            labelProgress = from + (to - from) * ease.Ease(t);
            PaintLabel();
            if (t >= 1) labelMotion?.Stop();
        });
        labelMotion.Start();
    }

    private void PaintLabel()
    {
        if (!floating) return;
        notch.VerticalAlignment = VerticalAlignment.Top;
        double height = Bounds.Height > 0 ? Bounds.Height : MinHeight > 0 ? MinHeight : 56;
        double restTop = labelTop ? 12 : (height - 24) / 2;
        // One continuous interpolation so the last frame lands exactly on the resting notched
        // style: a transform-based mid state swapped for a different font size at p = 1 jumped.
        double p = Math.Clamp(labelProgress, 0, 1);
        notch.RenderTransform = null;
        notch.Margin = new Thickness(labelInset + (12 - labelInset) * p, restTop + (-8 - restTop) * p, 0, 0);
        caption.FontSize = 16 - 4 * p;
        caption.LineHeight = 24 - 8 * p;
    }

    private void Refresh()
    {
        bool disabled = !field.IsEnabled;
        bool focused = !disabled && (expanded || field.IsKeyboardFocusWithin);
        // Avoid restarting brush transitions when focus moves into an open popup.
        var state = (disabled, focused, invalid);
        if (lastState == state) return;
        lastState = state;
        outline.BorderThickness = new Thickness(focused ? 2 : 1);
        var oldOutline = outlineInk; var oldCaption = captionInk;
        outlineInk = outline.Bind(Border.BorderBrushProperty, this.GetResourceObservable(disabled ? "DisabledFill" : invalid ? "Error" : focused ? "Primary" : "Outline"));
        captionInk = caption.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(disabled ? "DisabledInk" : invalid ? "Error" : focused ? "Primary" : "Muted"));
        oldOutline?.Dispose(); oldCaption?.Dispose();
    }
}
