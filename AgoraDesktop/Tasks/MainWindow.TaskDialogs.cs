using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed record TaskOption(string Id, string Label, string? Description = null);

    private async Task<string?> TaskOptionsAsync(string title, IEnumerable<TaskOption> options, string selected, bool confirm = false)
    {
        var dialog = new WebPageDialog(Get(title), ReducedMotion);
        var list = new StackPanel();
        var viewport = new ScrollViewer { Content = list, MaxHeight = Math.Max(120, ClientSize.Height - 260),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Button? focus = null;
        foreach (var option in options)
        {
            var radio = new RadioButton { GroupName = "TaskChoice", IsChecked = selected == option.Id, IsHitTestVisible = false,
                Focusable = false, VerticalAlignment = VerticalAlignment.Center, Width = 48, Padding = new Thickness(14, 0) };
            var caption = new TextBlock { Text = option.Label, FontSize = 16, LineHeight = 23, LetterSpacing = .5,
                FontWeight = selected == option.Id ? FontWeight.Bold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { caption } };
            if (option.Description is { } description)
            {
                var provider = new TextBlock { Text = description, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Opacity = .7 };
                provider.Bind(TextBlock.ForegroundProperty, provider.GetResourceObservable("Muted"));
                labels.Children.Add(provider);
            }
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("48,16,*"), Children = { radio, labels } };
            Grid.SetColumn(labels, 2);
            var row = new Button { Name = "TaskChoice" + list.Children.Count, Tag = option.Id, Content = grid, Classes = { "preview" },
                Padding = new Thickness(16, option.Description is null ? 12 : 16), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(row, option.Label);
            if (selected == option.Id) focus = row;
            row.Click += (_, _) =>
            {
                selected = option.Id;
                radio.IsChecked = true;
                if (!confirm) dialog.Dismiss(option.Id);
            };
            radio.IsCheckedChanged += (_, _) => caption.FontWeight = radio.IsChecked == true ? FontWeight.Bold : FontWeight.Normal;
            list.Children.Add(row);
        }
        dialog.Section.Children.Add(viewport);
        var cancel = PageDialogAction(confirm ? "Cancel" : "Close", "CloseTaskChoice");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(cancel);
        if (confirm)
        {
            var save = PageDialogAction("Save", "SaveTaskChoice");
            save.Click += (_, _) => dialog.Dismiss(selected);
            dialog.Footer.Children.Add(save);
        }
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, focus ?? cancel);
    }

    private async Task<bool> TaskFieldDialogAsync(string title, Control field, Func<bool>? valid = null, string action = "OK")
    {
        var dialog = new WebPageDialog(Get(title), ReducedMotion);
        var cancel = PageDialogAction("Cancel", "CancelTaskField");
        var save = PageDialogAction(action, "SaveTaskField");
        void Validate() => save.IsEnabled = valid?.Invoke() ?? true;
        field.AddHandler(TextBox.TextChangedEvent, (_, _) => Validate());
        field.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => Validate());
        Validate();
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => { Validate(); if (save.IsEnabled) dialog.Dismiss("save"); };
        dialog.Section.Children.Add(field);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, field is TextBox ? field : dialog) == "save";
    }

    private async Task<int[]?> TaskWeekdaysAsync(int[] selected)
    {
        var list = new StackPanel();
        var names = CultureInfo.CurrentCulture.DateTimeFormat.DayNames;
        for (int i = 0; i < 7; i++)
        {
            var check = new CheckBox { Name = "TaskDay" + i, Tag = i, IsChecked = selected.Contains(i),
                Content = names[i], MinHeight = 48, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
            list.Children.Add(check);
        }
        int[] Days() => list.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (int)box.Tag!).ToArray();
        var scroll = new ScrollViewer { MaxHeight = Math.Max(120, ClientSize.Height - 260), Content = list };
        return await TaskFieldDialogAsync("Days of Week", scroll, () => Days().Length > 0) ? Days() : null;
    }

    private static Button PickerCell(string text, bool selected, double size)
    {
        var cell = new Button { Content = text, Width = size, Height = size, MinHeight = 0, MinWidth = 0,
            Padding = default, FontSize = 14, Classes = { "preview" }, CornerRadius = new CornerRadius(size / 2),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (selected)
        {
            cell.Bind(Button.BackgroundProperty, cell.GetResourceObservable("Primary"));
            cell.Bind(Button.ForegroundProperty, cell.GetResourceObservable("OnPrimary"));
        }
        return cell;
    }

    private async Task<DateOnly?> TaskDatePickerAsync(DateOnly date, bool yearly)
    {
        var panel = new StackPanel { Spacing = 8 };
        int year = yearly ? 2000 : date.Year;
        int month = date.Month;
        if (yearly) date = new DateOnly(year, month, date.Day);
        void Render()
        {
            panel.Children.Clear();
            var first = new DateOnly(year, month, 1);
            var title = new TextBlock { Text = first.ToString(yearly ? "MMMM" : "Y"), FontSize = 18,
                FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
            var prev = MaterialControls.IconButton("PreviousMonth", Get("Previous"), ChatIcon(RightGeometry, 24), 40);
            prev.RenderTransform = new RotateTransform(180);
            var next = MaterialControls.IconButton("NextMonth", Get("Next"), ChatIcon(RightGeometry, 24), 40);
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,40,40"), Children = { title, prev, next } };
            Grid.SetColumn(prev, 1); Grid.SetColumn(next, 2);
            panel.Children.Add(header);
            void Move(int delta)
            {
                var target = first.AddMonths(delta);
                month = target.Month;
                if (!yearly) year = target.Year;
                Render();
            }
            prev.Click += (_, _) => Move(-1);
            next.Click += (_, _) => Move(1);
            var days = new UniformGrid { Columns = 7 };
            var format = CultureInfo.CurrentCulture.DateTimeFormat;
            int start = (int)format.FirstDayOfWeek;
            for (int i = 0; i < 7; i++)
                days.Children.Add(new TextBlock { Text = format.ShortestDayNames[(i + start) % 7], FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            for (int i = 0; i < ((int)first.DayOfWeek + 7 - start) % 7; i++) days.Children.Add(new Border());
            for (int day = 1; day <= DateTime.DaysInMonth(year, month); day++)
            {
                var value = new DateOnly(year, month, day);
                var cell = PickerCell(day.ToString(), value == date, 38);
                cell.Name = "TaskDate" + day;
                cell.Click += (_, _) => { date = value; Render(); };
                days.Children.Add(cell);
            }
            panel.Children.Add(days);
        }
        Render();
        return await TaskFieldDialogAsync(yearly ? "Select Month and Day" : "On", panel) ? date : null;
    }

    private async Task<TimeOnly?> TaskTimePickerAsync(TimeOnly initial)
    {
        int hour = initial.Hour, minute = initial.Minute;
        bool hours = true;
        var panel = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center };
        void Render()
        {
            panel.Children.Clear();
            Button Part(int value, bool active)
            {
                var part = new Button { Name = active ? "TaskTimeHour" : "TaskTimeMinute", Content = value.ToString("00"),
                    Width = 88, Height = 66, FontSize = 40, Classes = { "preview" }, CornerRadius = new CornerRadius(12) };
                part.Bind(Button.BackgroundProperty, part.GetResourceObservable(active == hours ? "PrimaryContainer" : "SurfaceHighest"));
                part.Click += (_, _) => { hours = active; Render(); };
                return part;
            }
            var hourPart = Part(hour, true);
            var minutePart = Part(minute, false);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
                Children = { hourPart, new TextBlock { Text = ":", FontSize = 38, VerticalAlignment = VerticalAlignment.Center }, minutePart } });
            var dial = new Canvas { Name = "TaskClockFace", Width = 252, Height = 252, Background = Brushes.Transparent };
            var face = new Border { CornerRadius = new CornerRadius(126), Child = dial, ClipToBounds = true };
            face.Bind(Border.BackgroundProperty, face.GetResourceObservable("SurfaceHighest"));
            panel.Children.Add(face);
            var hand = new Line { StartPoint = new Point(126, 126), StrokeThickness = 2 };
            hand.Bind(Shape.StrokeProperty, hand.GetResourceObservable("Primary"));
            dial.Children.Add(hand);
            Ellipse Dot(int size)
            {
                var dot = new Ellipse { Width = size, Height = size, IsHitTestVisible = false };
                dot.Bind(Shape.FillProperty, dot.GetResourceObservable("Primary"));
                dial.Children.Add(dot);
                return dot;
            }
            var center = Dot(8);
            Canvas.SetLeft(center, 122);
            Canvas.SetTop(center, 122);
            var marker = Dot(36);
            var cells = new Dictionary<int, Button>();
            Point Position(int value)
            {
                double angle = value * 2 * Math.PI / (hours ? 12 : 60);
                double radius = hours && (value > 12 || value == 0) ? 65 : 104;
                return new Point(126 + Math.Sin(angle) * radius, 126 - Math.Cos(angle) * radius);
            }
            void Select(int value)
            {
                if (hours) hour = value; else minute = value;
                (hours ? hourPart : minutePart).Content = value.ToString("00");
                var point = Position(value);
                hand.EndPoint = point;
                Canvas.SetLeft(marker, point.X - 18);
                Canvas.SetTop(marker, point.Y - 18);
                foreach (var (index, cell) in cells)
                    cell.Foreground = (IBrush)this.FindResource(index == value || (!hours && Math.Abs(index - value) is 1 or 59) ? "OnPrimary" : "OnSurface")!;
            }
            for (int i = 0; i < (hours ? 24 : 60); i += hours ? 1 : 5)
            {
                int value = i;
                var cell = PickerCell(value.ToString("00"), false, 36);
                cells.Add(value, cell);
                cell.Name = "TaskClock" + value;
                var point = Position(value);
                Canvas.SetLeft(cell, point.X - 18);
                Canvas.SetTop(cell, point.Y - 18);
                cell.Click += (_, _) => { Select(value); hours = false; Render(); };
                dial.Children.Add(cell);
            }
            Select(hours ? hour : minute);
            // Capture the entire dial so numeral buttons do not snap adjacent minutes to multiples of five.
            int? ValueAt(Point point)
            {
                double x = point.X - 126, y = 126 - point.Y;
                double radius = Math.Sqrt(x * x + y * y);
                if (radius < 20) return null;
                int ticks = hours ? 12 : 60;
                int tick = ((int)Math.Round(Math.Atan2(x, y) * ticks / (2 * Math.PI)) + ticks) % ticks;
                if (!hours) return tick;
                if (radius < 84) return tick == 0 ? 0 : tick + 12;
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
                if (hours) { hours = false; Render(); }
            };
        }
        Render();
        return await TaskFieldDialogAsync("At", panel) ? new TimeOnly(hour, minute) : null;
    }
}
