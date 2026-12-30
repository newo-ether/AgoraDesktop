using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class MaterialPickers(ISettingsSurface surface, StyledElement resources)
{
    // Repeat rules use Gregorian dates. Keep the user's regional formatting when
    // it matches the chosen UI language, including their preferred hour cycle.
    internal static CultureInfo TaskCalendarCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        if (UiText.Selection != "system" && culture.Name != UiText.Language &&
            !culture.Name.StartsWith(UiText.Language + "-", StringComparison.OrdinalIgnoreCase))
            culture = CultureInfo.GetCultureInfo(UiText.Language);
        if (culture.DateTimeFormat.Calendar is GregorianCalendar) return culture;
        if (culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault() is not { } calendar)
            return CultureInfo.InvariantCulture;
        var gregorian = (CultureInfo)culture.Clone();
        gregorian.DateTimeFormat.Calendar = calendar;
        return gregorian;
    }

    internal async Task<bool> ShowFieldDialogAsync(string title, Control field, Action capture,
        Func<bool>? valid = null, string action = "OK",
        double preferredWidth = 480, double preferredHeight = double.NaN)
    {
        if (surface.Closing || surface.DialogOpen) return false;
        var dialog = new MaterialPageDialog(UiText.Get(title), surface.ReducedMotion) { PreferredWidth = preferredWidth };
        dialog.Surface.Height = preferredHeight;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelTaskField");
        var save = MaterialControls.DialogAction(action, "SaveTaskField");
        void Validate() => save.IsEnabled = valid?.Invoke() ?? true;
        field.AddHandler(TextBox.TextChangedEvent, (_, _) => Validate());
        field.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => Validate());
        field.AddHandler(Button.ClickEvent, (_, _) => Validate(), handledEventsToo: true);
        Validate();
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) =>
        {
            if (surface.Closing || !dialog.IsLoaded || !dialog.Section.IsHitTestVisible) return;
            Validate();
            if (!save.IsEnabled) return;
            // Keep the accepted value stable throughout the dialog exit animation.
            capture();
            dialog.Dismiss("save");
        };
        dialog.Section.Children.Add(field);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        return await surface.ShowAsync(dialog, field is TextBox ? field : dialog) == "save" && !surface.Closing;
    }

    private static MaterialIcon Icon(string geometry, int size) => new()
    {
        Data = StreamGeometry.Parse(geometry), Width = size, Height = size, Viewport = 24
    };

    private static Button PickerCell(string text, double size) => new MaterialButton()
    {
        Content = text, Width = size, Height = size, MinHeight = 0, MinWidth = 0,
        Padding = default, FontSize = 14, CornerRadius = new CornerRadius(size / 2),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    private static void AnimatePickerColors(Button cell)
    {
        cell.Transitions = new Transitions
        {
            new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = MotionClock.Standard },
            new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = MotionClock.Standard }
        };
    }

    internal async Task<DateOnly?> PickDateAsync(DateOnly date, bool yearly, DateOnly today)
    {
        bool reduced = surface.ReducedMotion;
        // Keep the actions and headline stationary when the date input replaces the calendar.
        var panel = new StackPanel { Spacing = 8 };
        var mode = new MaterialPickerPages(reduced) { Name = "TaskDatePages" };
        var culture = TaskCalendarCulture();
        var format = culture.DateTimeFormat;
        var calendar = new StackPanel { Spacing = 4 };
        var headline = new TextBlock { Name = "TaskDateHeadline", FontSize = 28, LineHeight = 36, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var input = MaterialControls.TextField("TaskDateInput", "");
        input.VerticalAlignment = VerticalAlignment.Top;
        input.Margin = new Thickness(0, 8, 0, 0);
        bool Typing() => mode.Children.LastOrDefault() == input;
        bool years = false;
        int firstYear = Math.Min(1900, date.Year), lastYear = Math.Max(2100, date.Year);
        bool Valid() => yearly || (date >= today && (!Typing() || ParseDate(out _)));
        bool ParseDate(out DateOnly value) =>
            DateOnly.TryParseExact(input.Text, [format.ShortDatePattern, "yyyy-MM-dd"],
                culture, DateTimeStyles.AllowWhiteSpaces, out value) &&
            value >= today && value.Year <= lastYear;
        void UpdateHeadline()
        {
            string monthDay = format.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
            headline.Text = date.ToString(format.LongDatePattern.StartsWith("ddd", StringComparison.Ordinal)
                ? "ddd, " + monthDay : monthDay + " ddd", culture);
        }
        var arrow = Icon(RoundedIcons.KeyboardArrowDown, 20);
        var pages = new MaterialPickerPages(reduced) { Name = "TaskCalendarPages" };
        var title = new TextBlock { FontSize = yearly ? 18 : 14, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        if (yearly) date = new DateOnly(2000, date.Month, date.Day);
        var first = new DateOnly(date.Year, date.Month, 1);
        var prev = MaterialControls.IconButton("PreviousMonth", Get("Previous"), Icon(MainWindow.RightGeometry, 24), 40);
        var next = MaterialControls.IconButton("NextMonth", Get("Next"), Icon(MainWindow.RightGeometry, 24), 40);

        if (yearly)
        {
            var choose = new MaterialButton { Name = "TaskPickMonth", HorizontalAlignment = HorizontalAlignment.Center,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { title, Icon(RoundedIcons.KeyboardArrowDown, 24) } } };
            choose.Click += (_, _) => surface.ShowMenu(choose, Enumerable.Range(1, 12).Select(month =>
                new MaterialMenuItem("TaskMonth" + month, format.GetMonthName(month), "", () =>
                {
                    if (!choose.IsLoaded || surface.Closing || month == first.Month) return;
                    first = new DateOnly(2000, month, 1);
                    date = new DateOnly(2000, month, Math.Min(date.Day, DateTime.DaysInMonth(2000, month)));
                    ShowMonth();
                }, Selected: first.Month == month)));
            calendar.Children.Add(choose);
        }
        else
        {
            UpdateHeadline();
            var edit = MaterialControls.IconButton("TaskDateMode", Get("Switch to Date Input"), Icon(RoundedIcons.Edit, 24), 40);
            var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("*,40"), Children = { headline, edit } };
            Grid.SetColumn(edit, 1);
            panel.Children.Add(summary);
            var divider = new Border { Height = 1, Margin = new Thickness(-24, 4, -24, 0) };
            divider.Bind(Border.BackgroundProperty, divider.GetResourceObservable("OutlineVariant"));
            panel.Children.Add(divider);
            input.PlaceholderText = format.ShortDatePattern;
            input.TextChanging += (_, _) =>
            {
                if (!Typing()) return;
                bool valid = ParseDate(out var value);
                input.Classes.Set("invalid", !valid);
                if (!valid) return;
                date = value;
                first = new DateOnly(value.Year, value.Month, 1);
                UpdateHeadline();
            };
            edit.Click += (_, _) =>
            {
                bool typing = !Typing();
                mode.Show(typing ? input : calendar);
                edit.Content = Icon(typing ? RoundedIcons.CalendarMonth : RoundedIcons.Edit, 24);
                var label = Get(typing ? "Switch to Calendar" : "Switch to Date Input");
                ToolTip.SetTip(edit, label);
                Avalonia.Automation.AutomationProperties.SetName(edit, label);
                input.Text = date.ToString("d", culture);
                if (typing) { input.Focus(); input.SelectAll(); }
                else ShowMonth();
            };
            var choose = new MaterialButton { Name = "TaskPickYear", HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 0), Height = 40, CornerRadius = new CornerRadius(20),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { title, arrow } } };
            choose.Click += (_, _) => { if (years) ShowMonth(); else ShowYears(); };
            prev.RenderTransform = new RotateTransform(180);
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,40,40"), Children = { choose, prev, next } };
            Grid.SetColumn(prev, 1);
            Grid.SetColumn(next, 2);
            prev.Click += (_, _) => { first = first.AddMonths(-1); ShowMonth(); };
            next.Click += (_, _) => { first = first.AddMonths(1); ShowMonth(); };
            calendar.Children.Add(header);
        }
        calendar.Children.Add(new CrossfadeSurface(pages));
        mode.Show(calendar);
        panel.Children.Add(new CrossfadeSurface(mode));

        void Paint(Button cell, bool active, bool current)
        {
            cell.Background = (IBrush)resources.FindResource(active ? "Primary" : "SurfaceContainer")!;
            cell.Foreground = (IBrush)resources.FindResource(active ? "OnPrimary" : current ? "Primary" : "OnSurface")!;
            cell.BorderBrush = (IBrush)resources.FindResource("Primary")!;
            cell.BorderThickness = new Thickness(current && !active ? 1 : 0);
        }

        void ShowYears()
        {
            years = true;
            prev.IsVisible = next.IsVisible = false;
            arrow.RenderTransform = new RotateTransform(180);
            var grid = new UniformGrid { Columns = 3 };
            for (int year = firstYear; year <= lastYear; year++)
            {
                int chosen = year;
                var cell = PickerCell(year.ToString(), 36);
                cell.Name = "TaskYear" + year;
                cell.Width = 72;
                cell.Margin = new Thickness(0, 6);
                Paint(cell, year == first.Year, year == today.Year);
                cell.Click += (_, _) =>
                {
                    if (!years || !grid.IsLoaded || Typing()) return;
                    first = new DateOnly(chosen, first.Month, 1);
                    ShowMonth();
                };
                grid.Children.Add(cell);
            }
            var scroll = new ScrollViewer { Name = "TaskYearList", Content = grid, Height = 304,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            int row = (first.Year - firstYear) / 3;
            pages.Show(scroll);
            Dispatcher.UIThread.Post(() =>
            {
                if (years && TopLevel.GetTopLevel(scroll) != null)
                    scroll.Offset = new Vector(0, Math.Max(0, row * 48 - 129));
            }, DispatcherPriority.Loaded);
        }

        void ShowMonth()
        {
            years = false;
            arrow.RenderTransform = null;
            prev.IsVisible = next.IsVisible = true;
            title.Text = yearly ? format.GetMonthName(first.Month) : first.ToString("Y", culture);
            prev.IsEnabled = first > new DateOnly(firstYear, 1, 1);
            next.IsEnabled = first < new DateOnly(lastYear, 12, 1);
            var days = new UniformGrid { Columns = 7, Rows = yearly ? 5 : 7, Height = yearly ? 200 : 304 };
            if (!yearly)
            {
                int start = (int)format.FirstDayOfWeek;
                for (int i = 0; i < 7; i++)
                    days.Children.Add(new TextBlock { Text = format.ShortestDayNames[(i + start) % 7], FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                for (int i = 0; i < ((int)first.DayOfWeek + 7 - start) % 7; i++) days.Children.Add(new Border());
            }
            Button? selected = null;
            for (int day = 1; day <= DateTime.DaysInMonth(first.Year, first.Month); day++)
            {
                var value = first.AddDays(day - 1);
                var cell = PickerCell(day.ToString(), 40);
                cell.Name = "TaskDate" + day;
                if (value == date) selected = cell;
                cell.IsEnabled = yearly || value >= today;
                Paint(cell, value == date, !yearly && value == today);
                if (!reduced) AnimatePickerColors(cell);
                cell.Click += (_, _) =>
                {
                    if (selected == cell || pages.Children.LastOrDefault() != days || Typing() || !cell.IsEnabled) return;
                    if (selected is not null) Paint(selected, false, !yearly && date == today);
                    selected = cell;
                    date = value;
                    Paint(cell, true, !yearly && date == today);
                    UpdateHeadline();
                };
                days.Children.Add(cell);
            }
            pages.Show(days);
        }
        ShowMonth();
        // 568 minus 48dp margins, 45dp title, 64dp actions, 61dp summary
        // and divider. Leave 2dp for rounding on fractional display scales.
        if (!yearly) mode.Height = 348;
        DateOnly? chosenDate = null;
        bool accepted = await ShowFieldDialogAsync(yearly ? "Select Month and Day" : "Select date", panel,
            () => chosenDate = date, Valid, preferredWidth: 360, preferredHeight: yearly ? double.NaN : 568);
        return accepted ? chosenDate : null;
    }

    internal async Task<TimeOnly?> PickTimeAsync(TimeOnly initial, bool fullDay)
    {
        const double center = 126, outer = 104, inner = 65;
        int hour = initial.Hour, minute = initial.Minute;
        bool hours = true, reduced = surface.ReducedMotion;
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
        IBrush Brush(string role) => (IBrush)resources.FindResource(role)!;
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
            if (hours && dial.IsLoaded) motion.WhenSettled(() => SwitchUnit(false));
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
                cell.Click += (_, _) =>
                {
                    if (pages.Children.LastOrDefault() != numbers || !dial.IsLoaded) return;
                    Select(value, true);
                    AdvanceToMinutes();
                };
                numbers.Children.Add(cell);
            }
            pages.Show(numbers);
            motion.Move(Polar(hours ? DialHour() : minute), !initializing && !reduced);
        }
        hourPart.Content = HourText();
        minutePart.Content = minute.ToString("00");
        hourPart.Click += (_, _) => { if (dial.IsLoaded) SwitchUnit(true); };
        minutePart.Click += (_, _) => { if (dial.IsLoaded) SwitchUnit(false); };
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
        IPointer? captured = null;
        dial.DetachedFromVisualTree += (_, _) =>
        {
            if (captured?.Captured == dial) captured.Capture(null);
            captured = null;
        };
        dial.PointerCaptureLost += (_, _) => captured = null;
        dial.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(dial).Properties.IsLeftButtonPressed || ValueAt(e.GetPosition(dial)) is not int value) return;
            e.Handled = true;
            e.Pointer.Capture(dial);
            captured = e.Pointer;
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
        TimeOnly? chosenTime = null;
        return await ShowFieldDialogAsync("At", panel, () => chosenTime = new TimeOnly(hour, minute),
            preferredWidth: 328) ? chosenTime : null;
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
