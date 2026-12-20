using System;
using System.Collections.Generic;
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
    private async Task<TimeOnly?> PickTimeAsync(TimeOnly initial)
    {
        const double center = 126, outer = 104, inner = 65;
        int hour = initial.Hour, minute = initial.Minute;
        bool hours = true, reduced = ReducedMotion;
        var panel = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center };
        var hourPart = new MaterialButton { Name = "TaskTimeHour" };
        var minutePart = new MaterialButton { Name = "TaskTimeMinute" };
        foreach (var part in new[] { hourPart, minutePart })
        {
            part.Width = 88;
            part.Height = 66;
            part.FontSize = 40;
            part.CornerRadius = new CornerRadius(12);
        }
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { hourPart, new TextBlock { Text = ":", FontSize = 38, VerticalAlignment = VerticalAlignment.Center }, minutePart } });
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
            (value * Math.Tau / (hours ? 12 : 60), hours && (value > 12 || value == 0) ? inner : outer);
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

        void Select(int value)
        {
            pages.Finish();
            if (hours) hour = value; else minute = value;
            (hours ? hourPart : minutePart).Content = value.ToString("00");
            var (angle, radius) = Polar(value);
            DrawHand(angle, radius);
        }

        void SwitchUnit(bool toHours)
        {
            if (toHours == hours && cells.Count > 0) return;
            pages.Finish();
            var from = Polar(hours ? hour : minute);
            hours = toHours;
            var to = Polar(hours ? hour : minute);
            double arc = Math.IEEERemainder(to.Angle - from.Angle, Math.Tau);
            hourPart.Background = Brush(hours ? "PrimaryContainer" : "SurfaceHighest");
            minutePart.Background = Brush(!hours ? "PrimaryContainer" : "SurfaceHighest");
            hourPart.Foreground = hours ? Brush("OnPrimaryContainer") : normal;
            minutePart.Foreground = !hours ? Brush("OnPrimaryContainer") : normal;
            cells.Clear();
            var numbers = new Canvas();
            for (int i = 0; i < (hours ? 24 : 60); i += hours ? 1 : 5)
            {
                int value = i;
                var cell = PickerCell(value.ToString("00"), 36);
                cells.Add(value, cell);
                cell.Name = "TaskClock" + value;
                var (angle, radius) = Polar(value);
                var point = Position(angle, radius);
                Canvas.SetLeft(cell, point.X - 18);
                Canvas.SetTop(cell, point.Y - 18);
                cell.Click += (_, _) => { Select(value); SwitchUnit(false); };
                numbers.Children.Add(cell);
            }
            pages.Show(numbers, t => DrawHand(from.Angle + t * arc, from.Radius + t * (to.Radius - from.Radius)));
        }
        hourPart.Content = hour.ToString("00");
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
            if (radius < (inner + outer) / 2) return tick == 0 ? 0 : tick + 12;
            return tick == 0 ? 12 : tick;
        }
        dial.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(dial).Properties.IsLeftButtonPressed || ValueAt(e.GetPosition(dial)) is not int value) return;
            e.Handled = true;
            e.Pointer.Capture(dial);
            Select(value);
        }, RoutingStrategies.Tunnel);
        dial.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured == dial && ValueAt(e.GetPosition(dial)) is int value && value != (hours ? hour : minute))
                Select(value);
        };
        dial.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Captured != dial) return;
            e.Handled = true;
            e.Pointer.Capture(null);
            SwitchUnit(false);
        };
        return await ShowFieldDialogAsync("At", panel) ? new TimeOnly(hour, minute) : null;
    }
}
