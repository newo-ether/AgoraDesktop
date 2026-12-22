using System;
using System.Linq;
using System.Globalization;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.MaterialStats;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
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
