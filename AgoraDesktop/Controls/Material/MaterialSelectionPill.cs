using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class MaterialSelectionPill : MaterialButton
{
    private readonly CheckMark mark;
    private readonly TextBlock caption = new() { FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Medium };

    public MaterialSelectionPill(string label, bool reduced)
    {
        SetLabel(label);
        CornerRadius = new CornerRadius(22);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(10, 0);
        MinHeight = 44;
        mark = new CheckMark(this, reduced);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { mark, caption }
        };
        SetSelected(false);
        Transitions = new Transitions { Fade(BackgroundProperty), Fade(ForegroundProperty), Fade(BorderBrushProperty) };
    }

    public void SetLabel(string label)
    {
        caption.Text = label;
        AutomationProperties.SetName(this, label);
    }

    private static BrushTransition Fade(AvaloniaProperty property) => new()
    {
        Property = property, Duration = TimeSpan.FromMilliseconds(220), Easing = MotionClock.Standard
    };

    public void SetSelected(bool selected)
    {
        if (selected)
        {
            this.Bind(BackgroundProperty, this.GetResourceObservable("Selection"));
            BorderBrush = Brushes.Transparent;
        }
        else
        {
            Background = Brushes.Transparent;
            this.Bind(BorderBrushProperty, this.GetResourceObservable("Outline"));
        }
        this.Bind(ForegroundProperty, this.GetResourceObservable(selected ? "OnSelection" : "Muted"));
        mark.Select(selected);
    }

    private sealed class CheckMark : Control
    {
        private readonly MaterialSelectionPill owner;
        private readonly bool reduced;
        private readonly FrameTimer clock;
        private long started;
        private double from, progress, target;

        public CheckMark(MaterialSelectionPill owner, bool reduced)
        {
            this.owner = owner;
            this.reduced = reduced;
            Width = Height = 18;
            clock = new FrameTimer(this, Tick);
            owner.PropertyChanged += (_, e) => { if (e.Property == ForegroundProperty) InvalidateVisual(); };
            DetachedFromVisualTree += (_, _) => { clock.Stop(); progress = target; };
        }

        public void Select(bool selected)
        {
            target = selected ? 1 : 0;
            if (reduced || TopLevel.GetTopLevel(this) is null)
            {
                progress = target;
                InvalidateVisual();
                return;
            }
            from = progress;
            started = Stopwatch.GetTimestamp();
            clock.Start();
        }

        private void Tick()
        {
            double fraction = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 270);
            progress = from + (target - from) * fraction;
            InvalidateVisual();
            if (fraction >= 1) clock.Stop();
        }

        public override void Render(DrawingContext context)
        {
            using var scale = context.PushTransform(Matrix.CreateScale(18.0 / 24, 18.0 / 24));
            double width = 2 + 8 * Math.Min(1, progress / .3);
            double radius = 10 - width / 2;
            double tick = (progress - .25) / .75;
            if (tick <= 0)
            {
                context.DrawEllipse(null, new Pen(owner.Foreground, width), new Point(12, 12), radius, radius);
                return;
            }

            // Cut the check out of the disc so the animated container shows through.
            Geometry disc = new EllipseGeometry(new Rect(2, 2, 20, 20));
            if (width < 10)
                disc = new CombinedGeometry(GeometryCombineMode.Exclude, disc,
                    new EllipseGeometry(new Rect(2, 2, 20, 20).Deflate(width)));
            var path = new StreamGeometry();
            using (var line = path.Open())
            {
                var corner = new Point(10, 15.5);
                line.BeginFigure(new Point(6.5, 12), false);
                line.LineTo(new Point(6.5, 12) + new Vector(3.5, 3.5) * Math.Min(1, tick / .32));
                if (tick > .32) line.LineTo(corner + new Vector(7.5, -7.5) * ((tick - .32) / .68));
                line.EndFigure(false);
            }
            var cut = path.GetWidenedGeometry(new Pen(Brushes.Black, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
            context.DrawGeometry(owner.Foreground, null, new CombinedGeometry(GeometryCombineMode.Exclude, disc, cut));
        }
    }
}
