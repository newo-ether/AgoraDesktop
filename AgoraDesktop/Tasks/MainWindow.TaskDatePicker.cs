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
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private static Button PickerCell(string text, double size) => new()
    {
        Content = text, Width = size, Height = size, MinHeight = 0, MinWidth = 0,
        Padding = default, FontSize = 14, Classes = { "preview" }, CornerRadius = new CornerRadius(size / 2),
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

    private async Task<DateOnly?> TaskDatePickerAsync(DateOnly date, bool yearly)
    {
        bool reduced = ReducedMotion;
        var panel = new StackPanel { Spacing = 12 };
        var pages = new TaskPickerPages(reduced) { Name = "TaskCalendarPages" };
        var format = CultureInfo.CurrentCulture.DateTimeFormat;
        var title = new TextBlock { FontSize = 18, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        if (yearly) date = new DateOnly(2000, date.Month, date.Day);
        var first = new DateOnly(date.Year, date.Month, 1);
        var prev = MaterialControls.IconButton("PreviousMonth", Get("Previous"), ChatIcon(RightGeometry, 24), 40);
        var next = MaterialControls.IconButton("NextMonth", Get("Next"), ChatIcon(RightGeometry, 24), 40);

        if (yearly)
        {
            var choose = new Button { Name = "TaskPickMonth", Classes = { "preview" }, HorizontalAlignment = HorizontalAlignment.Center,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { title, ChatIcon(DownGeometry, 24) } } };
            choose.Click += (_, _) => OpenMessageMenu(choose, Enumerable.Range(1, 12).Select(month =>
                new WebMenuItem("TaskMonth" + month, format.GetMonthName(month), "", () =>
                {
                    int direction = Math.Sign(month - first.Month);
                    if (direction == 0) return;
                    first = new DateOnly(2000, month, 1);
                    date = new DateOnly(2000, month, Math.Min(date.Day, DateTime.DaysInMonth(2000, month)));
                    ShowMonth(direction);
                }, Selected: first.Month == month)));
            panel.Children.Add(choose);
        }
        else
        {
            prev.RenderTransform = new RotateTransform(180);
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,40,40"), Children = { title, prev, next } };
            Grid.SetColumn(prev, 1);
            Grid.SetColumn(next, 2);
            prev.Click += (_, _) => { first = first.AddMonths(-1); ShowMonth(-1); };
            next.Click += (_, _) => { first = first.AddMonths(1); ShowMonth(1); };
            panel.Children.Add(header);
        }
        panel.Children.Add(pages);

        void ShowMonth(int direction)
        {
            title.Text = yearly ? format.GetMonthName(first.Month) : first.ToString("Y");
            prev.IsEnabled = first > DateOnly.MinValue;
            next.IsEnabled = first < new DateOnly(9999, 12, 1);
            var days = new UniformGrid { Columns = 7, Rows = yearly ? 5 : 7 };
            if (!yearly)
            {
                int start = (int)format.FirstDayOfWeek;
                for (int i = 0; i < 7; i++)
                    days.Children.Add(new TextBlock { Text = format.ShortestDayNames[(i + start) % 7], FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                for (int i = 0; i < ((int)first.DayOfWeek + 7 - start) % 7; i++) days.Children.Add(new Border());
            }
            Button? selected = null;
            void Paint(Button cell, bool active)
            {
                cell.Background = (IBrush)this.FindResource(active ? "Primary" : "SurfaceContainer")!;
                cell.Foreground = (IBrush)this.FindResource(active ? "OnPrimary" : "OnSurface")!;
            }
            for (int day = 1; day <= DateTime.DaysInMonth(first.Year, first.Month); day++)
            {
                var value = first.AddDays(day - 1);
                var cell = PickerCell(day.ToString(), 40);
                cell.Name = "TaskDate" + day;
                if (value == date) selected = cell;
                Paint(cell, value == date);
                if (!reduced) AnimatePickerColors(cell);
                cell.Click += (_, _) =>
                {
                    if (selected == cell) return;
                    if (selected is not null) Paint(selected, false);
                    selected = cell;
                    date = value;
                    Paint(cell, true);
                };
                days.Children.Add(cell);
            }
            pages.Show(days, direction);
        }
        ShowMonth(0);
        return await TaskFieldDialogAsync(yearly ? "Select Month and Day" : "On", panel, picker: true) ? date : null;
    }
}
