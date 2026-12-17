using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Avalonia.Animation;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private static TextBlock StatText(string label, int size = 13, string color = "OnSurface", bool bold = false)
    {
        var text = new TextBlock { Text = label, FontSize = size, LineHeight = size * 1.3,
            FontWeight = bold ? FontWeight.Bold : FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(color));
        return text;
    }

    private static Border StatCard(Control child, string color = "Tonal1", int padding = 16)
    {
        var card = new Border { Child = child, Padding = new Thickness(padding), CornerRadius = new CornerRadius(24) };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable(color));
        return card;
    }

    private static Control StatGrid(params (string Icon, string Label, string Count)[] stats)
    {
        var panel = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 2, RowSpacing = 2 };
        for (int i = 0; i < stats.Length; i++)
        {
            var stat = stats[i];
            var icon = new WebIcon { Data = StreamGeometry.Parse(stat.Icon), Width = 20, Height = 20,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
            icon.Bind(WebIcon.ForegroundProperty, panel.GetResourceObservable("Primary"));
            var card = StatCard(new StackPanel { Children = { icon, StatText(stat.Count, 24, bold: true), StatText(Get(stat.Label), 13, "Muted") } });
            card.CornerRadius = new(i == 0 ? 24 : 5, i == 1 ? 24 : 5, i == 3 ? 24 : 5, i == 2 ? 24 : 5);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            panel.Children.Add(card);
        }
        return panel;
    }

    private static string StatCount(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1e9:0.#}B", >= 1_000_000 => $"{n / 1e6:0.#}M", >= 1000 => $"{n / 1e3:0.#}K", _ => n.ToString()
    };

    private void RenderUsageSettings(Page page)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        int[] periods = [7, 30, 90, 0];
        int period = 0, metric = 0;
        var selected = today;
        IReadOnlyList<UsageEntry> rows = [];
        var stats = UsageStats.Calculate(rows, today, 7);
        TransitioningContentControl Crossfade(int ms) => new()
        {
            PageTransition = ReducedMotion ? null : new CrossFade(TimeSpan.FromMilliseconds(ms))
        };
        var activity = Crossfade(240);
        var overview = new ContentControl();
        var totals = new ContentControl();
        var chart = Crossfade(200);
        var models = new ContentControl();
        DesktopPillTabs? metrics = null, range = null;
        metrics = new DesktopPillTabs([Get("Tokens"), Get("Requests")], "UsageMetric", ReducedMotion, i =>
        {
            metric = i; metrics!.Select(i); ShowActivity();
        });
        range = new DesktopPillTabs([Get("7 days"), Get("30 days"), Get("90 days"), Get("All")], "UsageRange", ReducedMotion, i =>
        {
            period = i; range!.Select(i); ShowPeriod();
        });
        metrics.Select(0, false);
        range.Select(0, false);
        page.Body.Children.Add(Page.Group("Activity", StatCard(new StackPanel { Spacing = 10, Children = { metrics, activity } })));
        page.Body.Children.Add(Page.Group("Overview", overview));
        page.Body.Children.Add(Page.Group("Token Statistics", new StackPanel { Spacing = 12, Children = { range, totals } }));
        page.Body.Children.Add(Page.Group("Tokens per Day", StatCard(chart)));
        page.Body.Children.Add(Page.Group("Tokens per Model", StatCard(models)));

        void ShowActivity() => activity.Content = UsageHeatmap(stats, today, selected, metric == 0, d => selected = d);
        void ShowPeriod()
        {
            stats = UsageStats.Calculate(rows, today, periods[period]);
            totals.Content = StatGrid((ExportIcon, "Input", StatCount(stats.Input)), (ImportIcon, "Output", StatCount(stats.Output)),
                (SettingsSymbols.Cached, "Cached Input", StatCount(stats.Cached)),
                (SettingsSymbols.Percent, "Cache Hit Rate", stats.HitRate is { } hit ? $"{hit * 100:F1}%" : "—"));
            chart.Content = UsageBars(stats.Days);
            var shares = new StackPanel { Spacing = 10 };
            var sum = stats.Models.Sum(m => m.Tokens);
            shares.Children.Add(StatText(Get("Total Tokens") + "   " + StatCount(sum), 16, bold: true));
            var shown = stats.Models.Length > 6 ? stats.Models.Take(5).Append(new UsageModel(Get("Other"),
                stats.Models.Skip(5).Sum(m => m.Tokens), stats.Models.Skip(5).Sum(m => m.Requests))) : stats.Models;
            var track = new Grid { Height = 16, ColumnSpacing = 2 };
            shares.Children.Add(track);
            int i = 0;
            var names = _runtime.ReadModelNames();
            foreach (var m in shown)
            {
                var portion = sum > 0 ? m.Tokens / (double)sum : 0;
                var opacity = 1 - .14 * i;
                track.ColumnDefinitions.Add(new ColumnDefinition(portion, GridUnitType.Star));
                var bar = StatCard(new Grid(), "Primary", 0); bar.Opacity = opacity;
                Grid.SetColumn(bar, i++); track.Children.Add(bar);
                var row = new Grid { ColumnDefinitions = new("12,*,Auto"), ColumnSpacing = 10 };
                var dot = StatCard(new Grid(), "Primary", 0); dot.Opacity = opacity; dot.Height = 12;
                row.Children.Add(dot);
                var label = StatText(m.Model == Get("Other") ? m.Model : names.Label(m.Model), 14);
                Grid.SetColumn(label, 1); row.Children.Add(label);
                var amount = StatText($"{StatCount(m.Tokens)}   {portion * 100:F1}%");
                Grid.SetColumn(amount, 2); row.Children.Add(amount);
                shares.Children.Add(row);
            }
            models.Content = shares;
        }

        int revision = 0;
        void Changed() => Dispatcher.UIThread.Post(Refresh);
        async void Refresh()
        {
            if (!ReferenceEquals(_settingsPage, page)) return;
            int version = ++revision;
            try
            {
                var result = await Task.Run(_runtime.Usage.Read);
                if (revision != version || !ReferenceEquals(_settingsPage, page)) return;
                rows = result;
                ShowPeriod();
                ShowActivity();
                string Days(int days) => days + " " + Get(days == 1 ? "day" : "days");
                overview.Content = StatGrid((SettingsSymbols.DataUsage, "Total Tokens", StatCount(stats.Total)),
                    (SettingsSymbols.SwapHoriz, "Requests", StatCount(stats.Requests)),
                    (SettingsSymbols.LocalFireDepartment, "Current Streak", Days(stats.Streak)),
                    (SettingsSymbols.EmojiEvents, "Longest Streak", Days(stats.Longest)));
                if (_runtime.Usage.WriteError is { } error) Notice(error.Message);
            }
            catch (Exception error) { if (ReferenceEquals(_settingsPage, page)) Notice(error.Message); }
        }
        page.AttachedToVisualTree += (_, _) => { _runtime.Usage.Changed += Changed; Refresh(); };
        page.DetachedFromVisualTree += (_, _) => { _runtime.Usage.Changed -= Changed; revision++; };
    }

    private static Control UsageHeatmap(UsageStats stats, DateOnly today, DateOnly selected, bool tokens, Action<DateOnly> choose)
    {
        long Value(DateOnly d) => stats.Activity.TryGetValue(d, out var v) ? tokens ? v.Tokens : v.Requests : 0;
        var culture = UsageCulture();
        var first = today.AddDays(-364 - (7 + (int)today.DayOfWeek - (int)culture.DateTimeFormat.FirstDayOfWeek) % 7);
        var values = stats.Activity.Keys.Select(Value).Where(v => v > 0).Order().ToArray();
        var thresholds = values.Length == 0 ? [] : new[] { .25, .50, .75 }.Select(p => values[(int)((values.Length - 1) * p)]).ToArray();
        var surface = new Canvas { Width = 800, Height = 128, Background = Brushes.Transparent };
        var label = StatText("", 11, "Muted");
        var outline = new Border { Width = 14, Height = 14, CornerRadius = new(7), BorderThickness = new(1), IsHitTestVisible = false };
        outline.Bind(Border.BorderBrushProperty, outline.GetResourceObservable("OnSurface"));
        void Place(Control c, double x, double y)
        {
            Canvas.SetLeft(c, x); Canvas.SetTop(c, y); surface.Children.Add(c);
        }
        var weekdays = new StackPanel { Margin = new Thickness(0, 18, 6, 0) };
        for (int i = 0; i < 7; i++)
        {
            var name = StatText(i % 2 == 1 ? first.AddDays(i).ToString("ddd", culture) : "", 11, "Muted");
            name.Height = 15;
            weekdays.Children.Add(name);
        }
        for (int i = 0; i <= today.DayNumber - first.DayNumber; i++)
        {
            var day = first.AddDays(i);
            double x = i / 7 * 15;
            if (day.Day == 1 && i / 7 < 51) Place(StatText(day.ToString("MMM", culture), 11, "Muted"), x, 0);
            var cell = StatCard(new Grid(), Value(day) > 0 ? "Primary" : "Muted", 0);
            cell.Width = cell.Height = 12;
            cell.Opacity = Value(day) == 0 ? .09 : .25 + .1875 * (1 + thresholds.Count(t => Value(day) > t));
            Place(cell, x, 18 + i % 7 * 15);
        }
        surface.Children.Add(outline);
        void SelectDate(DateOnly day)
        {
            choose(day);
            int i = day.DayNumber - first.DayNumber;
            Canvas.SetLeft(outline, i / 7 * 15 - 1); Canvas.SetTop(outline, 17 + i % 7 * 15);
            label.Text = $"{day.ToString("d", culture)} · {Value(day):N0} {Get(tokens ? "Tokens" : "Requests")}";
        }
        SelectDate(selected);
        surface.PointerPressed += (_, e) =>
        {
            var pt = e.GetPosition(surface);
            if (pt.X < 0 || pt.Y < 18 || pt.Y >= 123) return;
            var day = first.AddDays((int)(pt.X / 15) * 7 + (int)((pt.Y - 18) / 15));
            if (day <= today) SelectDate(day);
        };
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        legend.Children.Add(StatText(Get("Less"), 10, "Muted"));
        for (int i = 0; i < 5; i++)
        {
            var dot = StatCard(new Grid(), "Primary", 0);
            dot.Width = dot.Height = 9; dot.Opacity = .1 + i * .225;
            legend.Children.Add(dot);
        }
        legend.Children.Add(StatText(Get("More"), 10, "Muted"));
        var footer = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(legend, Dock.Right); footer.Children.Add(legend); footer.Children.Add(label);
        var area = new DockPanel { Children = { weekdays, ChartScroll(surface) } };
        return new StackPanel { Spacing = 6, Children = { area, footer } };
    }

    private static CultureInfo UsageCulture() => Selection == "system" ? CultureInfo.CurrentUICulture
        : CultureInfo.GetCultureInfo(Selection switch { "en" => "en-US", "zh" => "zh-CN", _ => Selection });

    private static ScrollViewer ChartScroll(Control content)
    {
        var scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.Loaded += (_, _) => scroll.Offset = new Vector(scroll.Extent.Width, 0);
        scroll.PointerWheelChanged += (_, e) =>
        {
            if (scroll.Extent.Width <= scroll.Viewport.Width || e.Delta.Y == 0) return;
            var before = scroll.Offset;
            scroll.Offset = new Vector(before.X - e.Delta.Y * 48, 0);
            e.Handled = before != scroll.Offset;
        };
        return scroll;
    }

    private static Control UsageBars(UsageDay[] days)
    {
        var plot = new UniformGrid { Rows = 1, MinWidth = days.Length * 24, Height = 152 };
        long max = Math.Max(1, days.Max(d => d.Tokens));
        var caption = StatText("", 13, "Muted");
        void Select(UsageDay d) => caption.Text = $"{d.Date.ToString("d", UsageCulture())} · {d.Tokens:N0} {Get("Tokens")}";
        Select(days[^1]);
        foreach (var day in days)
        {
            var bar = StatCard(new Grid(), "Primary", 0);
            bar.Height = Math.Max(2, day.Tokens * 128d / max); bar.MaxWidth = 44; bar.Margin = new Thickness(2, 0);
            bar.VerticalAlignment = VerticalAlignment.Bottom;
            var key = StatText(day.Date.ToString(days.Length <= 7 ? "ddd" : "dd", UsageCulture()), 11, "Muted");
            key.TextAlignment = TextAlignment.Center;
            var column = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 6, Background = Brushes.Transparent };
            column.Children.Add(bar); Grid.SetRow(key, 1); column.Children.Add(key);
            column.PointerPressed += (_, _) => Select(day);
            plot.Children.Add(column);
        }
        return new StackPanel { Spacing = 10, Children = { ChartScroll(plot), caption } };
    }
}
