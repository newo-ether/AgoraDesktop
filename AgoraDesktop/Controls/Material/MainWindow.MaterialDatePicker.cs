using System;
using System.Globalization;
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

public partial class MainWindow
{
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
        bool reduced = ReducedMotion;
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
        var arrow = ChatIcon(DownGeometry, 20);
        var pages = new MaterialPickerPages(reduced) { Name = "TaskCalendarPages" };
        var title = new TextBlock { FontSize = yearly ? 18 : 14, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        if (yearly) date = new DateOnly(2000, date.Month, date.Day);
        var first = new DateOnly(date.Year, date.Month, 1);
        var prev = MaterialControls.IconButton("PreviousMonth", Get("Previous"), ChatIcon(RightGeometry, 24), 40);
        var next = MaterialControls.IconButton("NextMonth", Get("Next"), ChatIcon(RightGeometry, 24), 40);

        if (yearly)
        {
            var choose = new MaterialButton { Name = "TaskPickMonth", HorizontalAlignment = HorizontalAlignment.Center,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { title, ChatIcon(DownGeometry, 24) } } };
            choose.Click += (_, _) => OpenMessageMenu(choose, Enumerable.Range(1, 12).Select(month =>
                new WebMenuItem("TaskMonth" + month, format.GetMonthName(month), "", () =>
                {
                    if (month == first.Month) return;
                    first = new DateOnly(2000, month, 1);
                    date = new DateOnly(2000, month, Math.Min(date.Day, DateTime.DaysInMonth(2000, month)));
                    ShowMonth();
                }, Selected: first.Month == month)));
            calendar.Children.Add(choose);
        }
        else
        {
            UpdateHeadline();
            var edit = MaterialControls.IconButton("TaskDateMode", Get("Switch to Date Input"), ChatIcon(EditGeometry, 24), 40);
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
                edit.Content = ChatIcon(typing ? RoundedIcons.CalendarMonth : EditGeometry, 24);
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
            cell.Background = (IBrush)this.FindResource(active ? "Primary" : "SurfaceContainer")!;
            cell.Foreground = (IBrush)this.FindResource(active ? "OnPrimary" : current ? "Primary" : "OnSurface")!;
            cell.BorderBrush = (IBrush)this.FindResource("Primary")!;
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
                    if (selected == cell) return;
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
        bool accepted = await ShowFieldDialogAsync(yearly ? "Select Month and Day" : "Select date", panel, Valid,
            preferredWidth: 360, preferredHeight: yearly ? double.NaN : 568);
        return accepted ? date : null;
    }
}
