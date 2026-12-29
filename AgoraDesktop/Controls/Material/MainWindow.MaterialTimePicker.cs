using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    internal async Task<TimeOnly?> PickTimeAsync(TimeOnly initial, bool fullDay)
    {
        const double center = 126, outer = 104, inner = 65;
        int hour = initial.Hour, minute = initial.Minute;
        bool hours = true, reduced = ReducedMotion;
        var format = TaskCalendarCulture().DateTimeFormat;
        int DialHour() => fullDay ? hour : (hour + 11) % 12 + 1;
        string HourText() => DialHour().ToString("00");
        var panel = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center };
        var hourPart = new MaterialButton { Name = "TaskTimeHour" };
        var minutePart = new MaterialButton { Name = "TaskTimeMinute" };
        foreach (var part in new[] { hourPart, minutePart })
        {
            part.Width = fullDay ? 96 : 80;
            part.Height = 72;
            part.FontSize = 46;
            part.Padding = default;
            part.CornerRadius = new CornerRadius(12);
        }
        var display = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { hourPart, new TextBlock { Text = ":", FontSize = 38, VerticalAlignment = VerticalAlignment.Center }, minutePart } };
        panel.Children.Add(display);
        var am = new MaterialButton { Name = "TaskAm", Content = string.IsNullOrEmpty(format.AMDesignator) ? "AM" : format.AMDesignator };
        var pm = new MaterialButton { Name = "TaskPm", Content = string.IsNullOrEmpty(format.PMDesignator) ? "PM" : format.PMDesignator };
        if (!fullDay)
        {
            foreach (var button in new[] { am, pm })
            {
                button.Height = 36;
                button.MinHeight = button.MinWidth = 0;
                button.Padding = new Thickness(8, 0);
                button.CornerRadius = button == am ? new CornerRadius(10, 10, 0, 0) : new CornerRadius(0, 0, 10, 10);
                button.Click += (_, _) => { hour = hour % 12 + (button == pm ? 12 : 0); PaintPeriod(); };
            }
            display.Children.Add(new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { am, pm } });
            PaintPeriod();
        }
        void PaintPeriod()
        {
            am.Background = Brush(hour < 12 ? "PrimaryContainer" : "SurfaceHighest");
            pm.Background = Brush(hour >= 12 ? "PrimaryContainer" : "SurfaceHighest");
            am.Foreground = Brush(hour < 12 ? "OnPrimaryContainer" : "OnSurface");
            pm.Foreground = Brush(hour >= 12 ? "OnPrimaryContainer" : "OnSurface");
        }
        var dial = new Canvas { Name = "TaskClockFace", Width = 252, Height = 252, Background = Brushes.Transparent };
        var face = new Border { CornerRadius = new CornerRadius(center), Child = dial, ClipToBounds = true };
        face.Bind(Border.BackgroundProperty, face.GetResourceObservable("SurfaceHighest"));
        panel.Children.Add(face);
        var hand = new Line { Name = "TaskClockHand", StartPoint = new Point(center, center), StrokeThickness = 2 };
        hand.Bind(Shape.StrokeProperty, hand.GetResourceObservable("Primary"));
        dial.Children.Add(hand);
        Ellipse Dot(int size)
        {
            var dot = new Ellipse { Width = size, Height = size, IsHitTestVisible = false };
            dot.Bind(Shape.FillProperty, dot.GetResourceObservable("Primary"));
            dial.Children.Add(dot);
            return dot;
        }
        var pivot = Dot(8);
        Canvas.SetLeft(pivot, center - 4);
        Canvas.SetTop(pivot, center - 4);
        var marker = Dot(36);
        var pages = new MaterialPickerPages(reduced) { Width = 252, Height = 252 };
        dial.Children.Add(new CrossfadeSurface(pages) { Width = 252, Height = 252 });
        var cells = new Dictionary<int, Button>();
        IBrush Brush(string role) => (IBrush)this.FindResource(role)!;
        var active = Brush("OnPrimary");
        var normal = Brush("OnSurface");

        (double Angle, double Radius) Polar(int value) =>
            (value * Math.Tau / (hours ? 12 : 60), hours && fullDay && (value > 12 || value == 0) ? inner : outer);
        Point Position(double angle, double radius) => new(center + Math.Sin(angle) * radius, center - Math.Cos(angle) * radius);

        void DrawHand(double angle, double radius)
        {
            var point = Position(angle, radius);
            hand.EndPoint = point;
            Canvas.SetLeft(marker, point.X - 18);
            Canvas.SetTop(marker, point.Y - 18);
            foreach (var (index, cell) in cells)
            {
                var (a, r) = Polar(index);
                var tick = Position(a, r);
                cell.Foreground = double.Hypot(tick.X - point.X, tick.Y - point.Y) < 18 ? active : normal;
            }
        }

        // A tap moves to the chosen hour first, then advances to minutes. An
        // interruption always starts at the currently rendered hand position.
        var motion = new ClockHandMotion(dial, Polar(DialHour()), DrawHand);
        void Select(int value, bool animate)
        {
            if (hours) hour = fullDay ? value : value % 12 + (hour >= 12 ? 12 : 0);
            else minute = value;
            (hours ? hourPart : minutePart).Content = hours ? HourText() : minute.ToString("00");
            motion.Move(Polar(value), animate && !reduced);
        }

        void AdvanceToMinutes()
        {
            if (hours) motion.WhenSettled(() => SwitchUnit(false));
        }

        void SwitchUnit(bool toHours)
        {
            motion.CancelAdvance();
            bool initializing = cells.Count == 0;
            if (toHours == hours && !initializing) return;
            hours = toHours;
            hourPart.Background = Brush(hours ? "PrimaryContainer" : "SurfaceHighest");
            minutePart.Background = Brush(!hours ? "PrimaryContainer" : "SurfaceHighest");
            hourPart.Foreground = hours ? Brush("OnPrimaryContainer") : normal;
            minutePart.Foreground = !hours ? Brush("OnPrimaryContainer") : normal;
            cells.Clear();
            var numbers = new Canvas();
            int last = !hours ? 55 : fullDay ? 23 : 12;
            for (int i = hours && !fullDay ? 1 : 0; i <= last; i += hours ? 1 : 5)
            {
                int value = i;
                var cell = PickerCell(hours && value != 0 ? value.ToString() : value.ToString("00"), 36);
                cell.Background = Brushes.Transparent;
                cells.Add(value, cell);
                cell.Name = "TaskClock" + value;
                var (angle, radius) = Polar(value);
                var point = Position(angle, radius);
                Canvas.SetLeft(cell, point.X - 18);
                Canvas.SetTop(cell, point.Y - 18);
                cell.Click += (_, _) => { Select(value, true); AdvanceToMinutes(); };
                numbers.Children.Add(cell);
            }
            pages.Show(numbers);
            motion.Move(Polar(hours ? DialHour() : minute), !initializing && !reduced);
        }
        hourPart.Content = HourText();
        minutePart.Content = minute.ToString("00");
        hourPart.Click += (_, _) => SwitchUnit(true);
        minutePart.Click += (_, _) => SwitchUnit(false);
        SwitchUnit(true);
        if (!reduced) { AnimatePickerColors(hourPart); AnimatePickerColors(minutePart); }

        int? ValueAt(Point point)
        {
            double x = point.X - center, y = center - point.Y;
            double radius = Math.Sqrt(x * x + y * y);
            if (radius < 20) return null;
            int ticks = hours ? 12 : 60;
            int tick = ((int)Math.Round(Math.Atan2(x, y) * ticks / Math.Tau) + ticks) % ticks;
            if (!hours) return tick;
            if (fullDay && radius < (inner + outer) / 2) return tick == 0 ? 0 : tick + 12;
            return tick == 0 ? 12 : tick;
        }
        dial.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(dial).Properties.IsLeftButtonPressed || ValueAt(e.GetPosition(dial)) is not int value) return;
            e.Handled = true;
            e.Pointer.Capture(dial);
            Select(value, true);
        }, RoutingStrategies.Tunnel);
        dial.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured == dial && ValueAt(e.GetPosition(dial)) is int value && value != (hours ? DialHour() : minute))
                Select(value, false);
        };
        dial.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Captured != dial) return;
            e.Handled = true;
            e.Pointer.Capture(null);
            AdvanceToMinutes();
        };
        return await ShowFieldDialogAsync("At", panel, preferredWidth: 328) ? new TimeOnly(hour, minute) : null;
    }

    private sealed class ClockHandMotion
    {
        private readonly FrameTimer timer;
        private readonly Action<double, double> draw;
        private readonly Avalonia.Animation.Easings.SplineEasing easing = MotionClock.Standard;
        private (double Angle, double Radius) position, origin, target;
        private long started;
        private Action? advance;

        public ClockHandMotion(Visual dial, (double Angle, double Radius) initial, Action<double, double> draw)
        {
            this.draw = draw;
            position = initial;
            timer = new FrameTimer(dial, Tick);
            dial.DetachedFromVisualTree += (_, _) =>
            {
                timer.Stop();
                CancelAdvance();
            };
        }

        public void WhenSettled(Action action)
        {
            if (timer.IsEnabled) advance = action;
            else action();
        }

        public void CancelAdvance() => advance = null;

        public void Move((double Angle, double Radius) next, bool animate)
        {
            timer.Stop();
            CancelAdvance();
            origin = position;
            target = next;
            if (animate && target != origin)
            {
                started = Stopwatch.GetTimestamp();
                timer.Start();
            }
            else position = target;
            draw(position.Angle, position.Radius);
        }

        private void Tick()
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 200);
            double fraction = easing.Ease(t);
            position = t >= 1 ? target :
                (origin.Angle + Math.IEEERemainder(target.Angle - origin.Angle, Math.Tau) * fraction,
                 origin.Radius + (target.Radius - origin.Radius) * fraction);
            draw(position.Angle, position.Radius);
            if (t < 1) return;
            timer.Stop();
            var complete = advance;
            advance = null;
            complete?.Invoke();
        }
    }
}
