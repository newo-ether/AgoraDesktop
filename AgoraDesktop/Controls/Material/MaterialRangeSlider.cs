using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// WebUI material.css: a 16px track, 6px handle gap and 4x44px handle.
public sealed class MaterialRangeSlider : Slider
{
    public MaterialRangeSlider(bool discrete, bool reduced)
    {
        Height = 44;
        MinHeight = 44;
        IsSnapToTickEnabled = discrete;
        TickFrequency = discrete ? 1 : .01;
        SmallChange = discrete ? 1 : .01;
        LargeChange = discrete ? 1 : .1;
        Template = new FuncControlTemplate<Slider>((slider, scope) =>
        {
            var handle = new Border { Width = 4, Height = 44, CornerRadius = new CornerRadius(2) };
            handle.Bind(BackgroundProperty, slider.GetResourceObservable("Primary"));
            if (!reduced) handle.Transitions = new Transitions { new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(200),
                Easing = MotionClock.Standard } };
            var thumb = new Thumb { Width = 4, Height = 44, Template = new FuncControlTemplate<Thumb>((_, _) => handle) };
            bool dragging = false;
            void Refresh()
            {
                handle.Width = slider.IsKeyboardFocusWithin || dragging ? 2 : 4;
                handle.Bind(BackgroundProperty, slider.GetResourceObservable(slider.IsEffectivelyEnabled ? "Primary" : "DisabledInk"));
            }
            slider.PropertyChanged += (_, change) =>
            {
                if (change.Property == IsKeyboardFocusWithinProperty || change.Property == IsEffectivelyEnabledProperty) Refresh();
            };
            var track = new Track { Name = "PART_Track", Orientation = Orientation.Horizontal, Thumb = thumb, IsHitTestVisible = false };
            scope.Register("PART_Track", track);
            // A single hit surface covers the painted range, including its handle
            // gaps. Capture keeps a track press draggable outside the control.
            var input = new Border { Background = Brushes.Transparent };
            IPointer? captured = null;
            void Seek(PointerEventArgs e)
            {
                double width = input.Bounds.Width - thumb.Bounds.Width;
                if (width <= 0) return;
                double fraction = Math.Clamp((e.GetPosition(input).X - thumb.Bounds.Width / 2) / width, 0, 1);
                if (slider.IsDirectionReversed) fraction = 1 - fraction;
                double value = slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
                if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
                    value = slider.Minimum + Math.Round((value - slider.Minimum) / slider.TickFrequency, MidpointRounding.AwayFromZero) * slider.TickFrequency;
                slider.SetCurrentValue(ValueProperty, Math.Clamp(value, slider.Minimum, slider.Maximum));
            }
            input.PointerPressed += (_, e) =>
            {
                if (captured is not null || !slider.IsEffectivelyEnabled || !e.GetCurrentPoint(input).Properties.IsLeftButtonPressed) return;
                slider.Focus();
                captured = e.Pointer; captured.Capture(input);
                dragging = true; Refresh(); Seek(e); e.Handled = true;
            };
            input.PointerMoved += (_, e) => { if (e.Pointer == captured) Seek(e); };
            input.PointerReleased += (_, e) =>
            {
                if (e.Pointer != captured) return;
                Seek(e); e.Pointer.Capture(null); e.Handled = true;
            };
            input.PointerCaptureLost += (_, _) => { captured = null; dragging = false; Refresh(); };
            track.Bind(Track.MinimumProperty, new Binding(nameof(Minimum)) { Source = slider });
            track.Bind(Track.MaximumProperty, new Binding(nameof(Maximum)) { Source = slider });
            track.Bind(Track.ValueProperty, new Binding(nameof(Value)) { Source = slider, Mode = BindingMode.TwoWay });
            return new Grid { Children = { new RangePaint(slider, discrete), track, input } };
        });
    }

    // The input layer handles pointer release after applying the final value.
    // Callers decide whether a changed value still needs committing.
    internal void BindCommit(Action commit)
    {
        AddHandler(PointerReleasedEvent, (_, _) => commit(), Avalonia.Interactivity.RoutingStrategies.Bubble,
            handledEventsToo: true);
        KeyUp += (_, _) => commit();
        LostFocus += (_, _) => commit();
    }

    private sealed class RangePaint : Control
    {
        private readonly Slider owner;
        private readonly bool discrete;
        private IBrush? active, inactive, disabledInk, disabledFill;
        public RangePaint(Slider owner, bool discrete)
        {
            this.owner = owner;
            this.discrete = discrete;
            IsHitTestVisible = false;
            owner.PropertyChanged += (_, _) => InvalidateVisual();
            this.GetResourceObservable("Primary").Subscribe(new BrushObserver(value => { active = value as IBrush; InvalidateVisual(); }));
            this.GetResourceObservable("Selection").Subscribe(new BrushObserver(value => { inactive = value as IBrush; InvalidateVisual(); }));
            this.GetResourceObservable("DisabledInk").Subscribe(new BrushObserver(value => { disabledInk = value as IBrush; InvalidateVisual(); }));
            this.GetResourceObservable("DisabledFill").Subscribe(new BrushObserver(value => { disabledFill = value as IBrush; InvalidateVisual(); }));
        }
        public override void Render(DrawingContext context)
        {
            double width = Bounds.Width;
            if (width <= 0 || owner.Maximum <= owner.Minimum) return;
            double fraction = Math.Clamp((owner.Value - owner.Minimum) / (owner.Maximum - owner.Minimum), 0, 1);
            double x = 2 + (width - 4) * fraction;
            var a = owner.IsEffectivelyEnabled ? active : disabledInk;
            var b = owner.IsEffectivelyEnabled ? inactive : disabledFill;
            using (context.PushClip(new RoundedRect(new Rect(0, 14, width, 16), 8)))
            {
                context.DrawRectangle(a, null, new Rect(0, 14, Math.Max(0, x - 8), 16));
                context.DrawRectangle(b, null, new Rect(Math.Min(width, x + 8), 14, Math.Max(0, width - x - 8), 16));
                int count = discrete ? (int)(owner.Maximum - owner.Minimum) : 1;
                for (int index = 0; index <= count; index++)
                {
                    double stop = 8 + (width - 16) * index / Math.Max(1, count);
                    if (Math.Abs(stop - x) < 10) continue;
                    context.DrawEllipse(stop < x ? b : a, null, new Point(stop, 22), 2, 2);
                }
            }
        }
        private sealed class BrushObserver(Action<object?> next) : IObserver<object?>
        {
            public void OnNext(object? value) => next(value);
            public void OnError(Exception error) { }
            public void OnCompleted() { }
        }
    }
}
