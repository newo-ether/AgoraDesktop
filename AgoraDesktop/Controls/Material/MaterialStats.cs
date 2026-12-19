using System;
using System.Linq;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class MaterialStats
{
    internal static TextBlock StatText(string label, int size = 13, string color = "OnSurface", bool bold = false)
    {
        var text = new TextBlock { Text = label, FontSize = size, LineHeight = size * 1.3,
            FontWeight = bold ? FontWeight.Bold : FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(color));
        return text;
    }

    internal static Border StatCard(Control child, string color = "Tonal1", int padding = 16)
    {
        var card = new Border { Child = child, Padding = new Thickness(padding), CornerRadius = new CornerRadius(24) };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable(color));
        return card;
    }

    internal static Control StatGrid(bool reduced, params (string Icon, string Label, string? Count)[] stats)
    {
        var panel = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 2, RowSpacing = 2 };
        for (int i = 0; i < stats.Length; i++)
        {
            var stat = stats[i];
            var icon = new WebIcon { Data = StreamGeometry.Parse(stat.Icon), Width = 20, Height = 20,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
            icon.Bind(WebIcon.ForegroundProperty, panel.GetResourceObservable("Primary"));
            Control value;
            if (stat.Count is null)
            {
                // StatsCardContent: StatsPlaceholder(72.dp, 24.dp, padding vertical 4.dp).
                var placeholder = MaterialShimmer.Placeholder(72, 24, reduced, "StatsValuePlaceholder");
                placeholder.Margin = new Thickness(0, 4);
                value = placeholder;
            }
            else value = StatText(stat.Count, 24, bold: true);
            var card = StatCard(new StackPanel { Children = { icon, value, StatText(Get(stat.Label), 13, "Muted") } });
            card.CornerRadius = new(i == 0 ? 24 : 5, i == 1 ? 24 : 5, i == 3 ? 24 : 5, i == 2 ? 24 : 5);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            panel.Children.Add(card);
        }
        return panel;
    }

    private static readonly string[] SegmentRoles =
        ["Primary", "Secondary", "Tertiary", "Outline", "InversePrimary", "OnSelection", "OnTertiaryContainer"];

    internal static Control EmptyTrack(bool reduced) => MaterialShimmer.Fill(1, 12, reduced, "EmptyUsageTrack");

    // ShareGroup while its shares have not arrived: the same track and legend rows, with the
    // figure slots carried by placeholder capsules.
    internal static StackPanel BreakdownLoading(string[] labels, bool reduced, double gap = 12)
    {
        var chart = new StackPanel { Spacing = gap };
        var track = new Border { Height = 12, CornerRadius = new(6), ClipToBounds = true };
        track.Bind(Border.BackgroundProperty, track.GetResourceObservable("SurfaceVariant"));
        var legend = new StackPanel { Spacing = 6 };
        chart.Children.Add(track);
        chart.Children.Add(legend);
        for (int i = 0; i < labels.Length; i++)
        {
            var role = SegmentRoles[i % SegmentRoles.Length];
            var row = new Grid { ColumnDefinitions = new("10,8,*,12,Auto") };
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new(5), VerticalAlignment = VerticalAlignment.Center };
            dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable(role));
            var name = StatText(Get(labels[i]));
            name.FontWeight = FontWeight.Normal;
            var amount = MaterialShimmer.Placeholder(44, 12, reduced, "BreakdownValuePlaceholder" + i);
            amount.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(name, 2);
            Grid.SetColumn(amount, 4);
            row.Children.Add(dot);
            row.Children.Add(name);
            row.Children.Add(amount);
            legend.Children.Add(row);
        }
        return chart;
    }

    // Measure fractions against the full track, then leave a gap between neighboring segments.
    private sealed class SegmentTrack : Panel
    {
        private readonly double[] sizes;

        internal SegmentTrack(double[] target, double[]? previous)
        {
            sizes = target;
            if (previous == null || previous.SequenceEqual(target)) return;
            sizes = (double[])target.Clone();
            Array.Copy(previous, sizes, Math.Min(previous.Length, sizes.Length));
            var ease = MotionClock.Standard;
            long start = 0;
            FrameTimer? clock = null;
            clock = new FrameTimer(this, () =>
            {
                double t = Math.Min(1, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 400);
                double p = ease.Ease(t);
                for (int i = 0; i < Math.Min(sizes.Length, previous.Length); i++)
                    sizes[i] = previous[i] + p * (target[i] - previous[i]);
                InvalidateArrange();
                if (t >= 1) clock!.Stop();
            });
            AttachedToVisualTree += (_, _) => { start = Stopwatch.GetTimestamp(); clock.Start(); };
            DetachedFromVisualTree += (_, _) => clock.Stop();
        }

        protected override Size ArrangeOverride(Size size)
        {
            double x = 0;
            for (int i = 0; i < sizes.Length; i++)
            {
                double width = sizes[i] > 0 ? Math.Clamp(size.Width * sizes[i], Math.Min(4, size.Width), size.Width) : 0;
                width = Math.Clamp(width, 0, Math.Max(0, size.Width - x));
                Children[i].Arrange(new Rect(x, 0, width, size.Height));
                if (width > 0) x += width + 2;
            }
            return size;
        }
    }

    internal static StackPanel Breakdown((string Label, long Size, string Value)[] parts, double gap = 12,
        bool lastIsOther = false, double[]? previous = null)
    {
        var chart = new StackPanel { Spacing = gap };
        long total = Math.Max(1, parts.Sum(x => x.Size));
        var track = new SegmentTrack(parts.Select(p => (double)p.Size / total).ToArray(), previous);
        var frame = new Border { Child = track, Height = 12, CornerRadius = new(6), ClipToBounds = true };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("SurfaceVariant"));
        var legend = new StackPanel { Spacing = 6 };
        chart.Children.Add(frame);
        chart.Children.Add(legend);
        for (int i = 0; i < parts.Length; ++i)
        {
            var (label, _, value) = parts[i];
            var role = lastIsOther && i == parts.Length - 1 ? "OutlineVariant" : SegmentRoles[i % SegmentRoles.Length];
            var segment = new Border();
            segment.Bind(Border.BackgroundProperty, segment.GetResourceObservable(role));
            track.Children.Add(segment);
            var row = new Grid { ColumnDefinitions = new("10,8,*,12,Auto") };
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new(5), VerticalAlignment = VerticalAlignment.Center };
            dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable(role));
            var name = StatText(label);
            var amount = StatText(value, 13, "Muted");
            name.FontWeight = amount.FontWeight = FontWeight.Normal;
            Grid.SetColumn(name, 2);
            Grid.SetColumn(amount, 4);
            row.Children.Add(dot);
            row.Children.Add(name);
            row.Children.Add(amount);
            legend.Children.Add(row);
        }
        return chart;
    }
}
