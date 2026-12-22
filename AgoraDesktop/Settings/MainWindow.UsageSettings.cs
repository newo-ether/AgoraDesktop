using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Globalization;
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
using static AgoraDesktop.MaterialStats;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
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
        IReadOnlyList<UsageEntry>? rows = null;
        var stats = UsageStats.Calculate([], today, 7);
        WebCrossfade Crossfade(int ms) => new(durationMs: ReducedMotion ? 0 : ms);
        var activity = Crossfade(240);
        var overview = new ContentControl();
        var totals = new ContentControl();
        var chart = Crossfade(200);
        var models = new ContentControl();
        double[]? previousShares = null;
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

        void ShowActivity() => activity.Update(UsageHeatmap(stats, today, selected, metric == 0, ReducedMotion, d => selected = d));
        void ShowPeriod()
        {
            bool loaded = rows is not null;
            stats = UsageStats.Calculate(rows ?? [], today, periods[period]);
            totals.Content = StatGrid(ReducedMotion,
                (ExportIcon, "Input", loaded ? StatCount(stats.Input) : null),
                (ImportIcon, "Output", loaded ? StatCount(stats.Output) : null),
                (SettingsSymbols.Cached, "Cached Input", loaded ? StatCount(stats.Cached) : null),
                (SettingsSymbols.Percent, "Cache Hit Rate", loaded ? stats.HitRate is { } hit ? $"{hit * 100:F1}%" : "—" : null));
            chart.Update(UsageBars(stats.Days, ReducedMotion));
            var shares = new StackPanel { Spacing = 16, Name = "UsageModelShares" };
            var totalLabel = StatText(Get("Total Tokens"), 11, "Muted");
            totalLabel.FontWeight = FontWeight.Normal;
            totalLabel.LetterSpacing = .4;
            if (!loaded)
            {
                // ShareGroup while shares == null: 112x30 total, a full-width shimmer track and
                // a 160x14 legend placeholder.
                var totalPlaceholder = MaterialShimmer.Placeholder(112, 30, ReducedMotion, "UsageTotalPlaceholder");
                totalPlaceholder.Margin = new Thickness(0, 2);
                shares.Children.Add(new StackPanel { Spacing = 2, Children = { totalLabel, totalPlaceholder } });
                shares.Children.Add(EmptyTrack(ReducedMotion));
                shares.Children.Add(MaterialShimmer.Placeholder(160, 14, ReducedMotion, "UsageModelsPlaceholder"));
                models.Content = shares;
                return;
            }
            var sum = stats.Models.Sum(m => m.Tokens);
            shares.Children.Add(new StackPanel { Spacing = 2, Children =
                { totalLabel, StatText(StatCount(sum), 28, bold: true) } });
            long Weight(UsageModel model) => sum > 0 ? model.Tokens : model.Requests;
            var denominator = Math.Max(1, stats.Models.Sum(Weight));
            var names = _runtime.ReadModelNames();
            bool more = stats.Models.Length > 6;
            var items = stats.Models.Take(more ? 5 : 6).Select(m => (Label: names.Label(m.Model), Size: Weight(m))).ToList();
            if (more) items.Add((Get("Other"), stats.Models.Skip(5).Sum(Weight)));
            if (items.Count == 0) shares.Children.Add(EmptyTrack(ReducedMotion));
            else shares.Children.Add(Breakdown(items.Select(part =>
                (part.Label, part.Size, $"{StatCount(part.Size)} · {(part.Size * 100d / denominator).ToString("F1", UsageCulture())}%"))
                .ToArray(), 16, more, previousShares));
            previousShares = ReducedMotion ? null : items.Select(part => (double)part.Size / denominator).ToArray();
            models.Content = shares;
        }
        // StatsCardContent renders a null figure through StatsPlaceholder(72, 24).
        overview.Content = StatGrid(ReducedMotion,
            (SettingsSymbols.DataUsage, "Total Tokens", null),
            (SettingsSymbols.SwapHoriz, "Requests", null),
            (SettingsSymbols.LocalFireDepartment, "Current Streak", null),
            (SettingsSymbols.EmojiEvents, "Longest Streak", null));
        ShowPeriod();
        ShowActivity();

        int revision = 0;
        // Ledger writes arrive in bursts. Do not replace the chart under a pointer on each row.
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        debounce.Tick += (_, _) => { debounce.Stop(); Refresh(); };
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_settingsPage, page)) return;
            debounce.Stop();
            debounce.Start();
        });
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
                overview.Content = StatGrid(ReducedMotion,
                    (SettingsSymbols.DataUsage, "Total Tokens", StatCount(stats.Total)),
                    (SettingsSymbols.SwapHoriz, "Requests", StatCount(stats.Requests)),
                    (SettingsSymbols.LocalFireDepartment, "Current Streak", Days(stats.Streak)),
                    (SettingsSymbols.EmojiEvents, "Longest Streak", Days(stats.Longest)));
                if (_runtime.Usage.WriteError is { } error) Notice(error.Message);
            }
            catch (Exception error) { if (ReferenceEquals(_settingsPage, page)) Notice(error.Message); }
        }
        page.AttachedToVisualTree += (_, _) => { _runtime.Usage.Changed += Changed; Refresh(); };
        page.DetachedFromVisualTree += (_, _) => { _runtime.Usage.Changed -= Changed; debounce.Stop(); revision++; };
    }

    internal static Control UsageHeatmap(UsageStats stats, DateOnly today, DateOnly selected, bool tokens, bool reduced, Action<DateOnly> choose)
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
        var scroll = ChartScroll(surface, reduced);
        scroll.Name = "UsageActivityScroll";
        var area = new DockPanel { Children = { weekdays, scroll } };
        return new StackPanel { Spacing = 6, Children = { area, footer } };
    }

    private static CultureInfo UsageCulture() => Selection == "system" ? CultureInfo.CurrentUICulture
        : CultureInfo.GetCultureInfo(Selection switch { "en" => "en-US", "zh" => "zh-CN", _ => Selection });

    private static ScrollViewer ChartScroll(Control content, bool reduced)
    {
        var scroll = new ScrollViewer { Content = content, AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.Loaded += (_, _) => scroll.Offset = new Vector(scroll.Extent.Width, 0);
        scroll.PointerWheelChanged += (_, e) =>
        {
            if (scroll.Extent.Width <= scroll.Viewport.Width || e.Delta.Y == 0) return;
            var before = scroll.Offset;
            scroll.Offset = new Vector(before.X - e.Delta.Y * 48, 0);
            e.Handled = before != scroll.Offset;
        };
        // Keep the scale fixed. Only the bars and date labels scroll.
        var left = new GradientStop(Colors.Black, 0);
        var right = new GradientStop(Colors.Black, 1);
        var leftEnd = new GradientStop(Colors.Black, .1);
        var rightStart = new GradientStop(Colors.Black, .9);
        var easing = MotionClock.Standard;
        long started = 0;
        double fromLeft = 1, fromRight = 1, toLeft = 1, toRight = 1;
        void Draw(double progress)
        {
            left.Color = Color.FromArgb((byte)Math.Round(255 * (fromLeft + (toLeft - fromLeft) * progress)), 0, 0, 0);
            right.Color = Color.FromArgb((byte)Math.Round(255 * (fromRight + (toRight - fromRight) * progress)), 0, 0, 0);
        }
        FrameTimer? fade = null;
        fade = new FrameTimer(scroll, () =>
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 200);
            Draw(t >= 1 ? 1 : easing.Ease(t));
            if (t >= 1) fade!.Stop();
        });
        scroll.DetachedFromVisualTree += (_, _) => fade.Stop();
        var mask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { left, leftEnd, rightStart, right }
        };
        void Update()
        {
            if (scroll.Presenter is not Control contentPresenter) return;
            var width = scroll.Viewport.Width;
            if (width <= 0 || scroll.Extent.Width <= width)
            {
                fade.Stop();
                contentPresenter.OpacityMask = null;
                fromLeft = fromRight = toLeft = toRight = 1;
                Draw(1);
                return;
            }
            leftEnd.Offset = Math.Min(.5, 24 / width);
            rightStart.Offset = 1 - leftEnd.Offset;
            contentPresenter.OpacityMask = mask;
            double l = scroll.Offset.X > .5 ? 0 : 1;
            double r = scroll.Offset.X + scroll.Viewport.Width < scroll.Extent.Width - .5 ? 0 : 1;
            if (toLeft != l || toRight != r)
            {
                fromLeft = left.Color.A / 255d;
                fromRight = right.Color.A / 255d;
                toLeft = l;
                toRight = r;
                started = Stopwatch.GetTimestamp();
                if (reduced) Draw(1); else fade.Start();
            }
        }
        scroll.ScrollChanged += (_, e) => { if (e.Source == scroll) Update(); };
        scroll.SizeChanged += (_, _) => Update();
        scroll.Loaded += (_, _) => Update();
        return scroll;
    }

}
