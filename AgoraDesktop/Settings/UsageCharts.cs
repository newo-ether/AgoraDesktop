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
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;
using static AgoraDesktop.MaterialStats;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal static class UsageCharts
{
    internal static string StatCount(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1e9:0.#}B", >= 1_000_000 => $"{n / 1e6:0.#}M", >= 1000 => $"{n / 1e3:0.#}K", _ => n.ToString()
    };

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

    internal static CultureInfo UsageCulture() => Selection == "system" ? CultureInfo.CurrentUICulture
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

    internal static Control UsageBars(UsageDay[] days, bool reduced)
    {
        var culture = UsageCulture();
        long maximum = Math.Max(1, days.Max(d => d.Tokens));
        var caption = StatText("", 13, "Muted");
        caption.Name = "UsageDayCaption";
        caption.FontWeight = FontWeight.Normal;
        caption.LetterSpacing = .25;
        void Describe(UsageDay day)
        {
            string pattern = culture.TwoLetterISOLanguageName switch
            {
                "zh" or "ja" => "yyyy年M月d日", "en" => "MMM d, yyyy", _ => "d MMM yyyy"
            };
            caption.Text = Get(day.Tokens == 1 ? "%1$s · %2$s token" : "%1$s · %2$s tokens")
                .Replace("%1$s", day.Date.ToString(pattern, culture)).Replace("%2$s", StatCount(day.Tokens));
        }

        Describe(days[^1]);
        var plot = new UsagePlot(days, maximum, culture, Describe);
        var scroll = ChartScroll(plot, reduced);
        scroll.Name = "UsageDayScroll";
        var root = new Grid { ColumnDefinitions = new("40,*"), MinHeight = 138 };
        foreach (var (value, y) in new[] { (maximum, 10d), (maximum / 2, 65d), (0L, 120d) })
        {
            var tick = StatText(StatCount(value), 11, "Muted");
            tick.LineHeight = 15;
            tick.LetterSpacing = .5;
            tick.TextAlignment = TextAlignment.Right;
            tick.VerticalAlignment = VerticalAlignment.Top;
            tick.Margin = new Thickness(0, Math.Clamp(y - 7.5, 0, 105), 6, 0);
            root.Children.Add(tick);
            var line = new Border { Height = 1, Opacity = y == 120 ? 1 : .55,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, y, 0, 0) };
            line.Bind(Border.BackgroundProperty, line.GetResourceObservable("OutlineVariant"));
            Grid.SetColumn(line, 1);
            root.Children.Add(line);
        }
        Grid.SetColumn(scroll, 1);
        root.Children.Add(scroll);

        void Update()
        {
            plot.Start = scroll.Offset.X;
            plot.VisibleWidth = scroll.Viewport.Width;
            plot.InvalidateVisual();
        }
        scroll.ScrollChanged += (_, _) => Update();
        scroll.SizeChanged += (_, _) =>
        {
            double width = scroll.Bounds.Width;
            if (width <= 0) return;
            plot.Width = days.Length <= 30 ? width : width * days.Length / 30;
            Update();
            Dispatcher.UIThread.Post(() => scroll.Offset = new Vector(scroll.Extent.Width, 0), DispatcherPriority.Loaded);
        };
        return new StackPanel { Spacing = 8, Children = { root, caption } };
    }

    private sealed class UsagePlot : Control
    {
        private readonly UsageDay[] days;
        private readonly long maximum;
        private readonly CultureInfo culture;
        private readonly string[] labels;
        private int picked = -1;
        public double Start { get; set; }
        public double VisibleWidth { get; set; }

        internal UsagePlot(UsageDay[] days, long maximum, CultureInfo culture, Action<UsageDay> describe)
        {
            this.days = days;
            this.maximum = maximum;
            this.culture = culture;
            Height = 138;
            Name = "UsageDayBars";
            labels = days.Select(day => day.Date.ToString("MMM d", culture)).ToArray();
            Point? down = null;
            PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) down = e.GetPosition(this);
            };
            PointerCaptureLost += (_, _) => down = null;
            PointerReleased += (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left || down is not { } start) return;
                down = null;
                var point = e.GetPosition(this);
                if (Bounds.Width <= 0 || ((Vector)(point - start)).Length > 6 || !new Rect(Bounds.Size).Contains(point)) return;
                var index = Math.Clamp((int)(e.GetPosition(this).X / Bounds.Width * days.Length), 0, days.Length - 1);
                picked = picked == index ? -1 : index;
                describe(picked < 0 ? days[^1] : days[picked]);
                InvalidateVisual();
                e.Handled = true;
            };
        }

        public override void Render(DrawingContext context)
        {
            if (Bounds.Width <= 0) return;
            IBrush Ink(string key) => (IBrush)this.FindResource(key)!;
            var primary = Ink("Primary");
            var tertiary = Ink("Tertiary");
            var empty = Ink("SurfaceVariant");
            var muted = Ink("Muted");
            var type = new Typeface(GetValue(TextBlock.FontFamilyProperty), FontStyle.Normal, FontWeight.Medium);
            FormattedText Label(int i) => new(labels[i], culture, FlowDirection.LeftToRight, type, 11, muted);
            double step = Bounds.Width / days.Length;
            double barWidth = Math.Max(1, step - 3), radius = Math.Min(6, barWidth / 2);
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            int first = Math.Max(0, (int)(Start / step) - 1);
            int last = Math.Min(days.Length, (int)Math.Ceiling((Start + VisibleWidth) / step) + 1);
            for (int i = first; i < last; ++i)
            {
                double height = Math.Max(2, days[i].Tokens * 110d / maximum);
                var ink = days[i].Tokens == 0 ? empty : picked == i ? tertiary : primary;
                context.DrawRectangle(ink, null, new Rect(i * step + (step - barWidth) / 2, 120 - height, barWidth, height), radius, radius);
            }

            var end = Label(days.Length - 1);
            double endX = Bounds.Width - end.Width;
            if (labelWidth == 0)
                labelWidth = Enumerable.Range(0, Math.Min(366, labels.Length)).Max(i => Label(i).Width);
            int stride = Math.Max(1, (int)Math.Ceiling((labelWidth + 8) / step));
            for (int i = first / stride * stride; i < Math.Min(last, days.Length - 1); i += stride)
            {
                var tick = Label(i);
                var x = i * step;
                if (x + tick.Width + 8 <= endX) context.DrawText(tick, new Point(x, 124));
            }
            context.DrawText(end, new Point(endX, 124));
        }

        private double labelWidth;
    }
}
