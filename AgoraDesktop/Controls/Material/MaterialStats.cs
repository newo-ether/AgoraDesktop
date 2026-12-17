using System;
using System.Linq;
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

    internal static Control StatGrid(params (string Icon, string Label, string Count)[] stats)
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

    private static readonly string[] SegmentRoles =
        ["Primary", "Secondary", "Tertiary", "Outline", "InversePrimary", "OnSelection", "OnTertiaryContainer"];

    internal static StackPanel Breakdown((string Label, long Size, string Value)[] parts, double gap = 12)
    {
        var chart = new StackPanel { Spacing = gap };
        var track = new Grid { ColumnSpacing = 2 };
        var frame = new Border { Child = track, Height = 12, CornerRadius = new(6), ClipToBounds = true };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("SurfaceVariant"));
        var legend = new StackPanel { Spacing = 6 };
        chart.Children.Add(frame);
        chart.Children.Add(legend);
        var total = parts.Sum(x => x.Size);
        for (int i = 0; i < parts.Length; ++i)
        {
            var (label, size, value) = parts[i];
            var role = SegmentRoles[i % SegmentRoles.Length];
            if (size > 0)
            {
                var segment = new Border();
                segment.Bind(Border.BackgroundProperty, segment.GetResourceObservable(role));
                Grid.SetColumn(segment, track.ColumnDefinitions.Count);
                track.ColumnDefinitions.Add(new ColumnDefinition((double)size / total, GridUnitType.Star));
                track.Children.Add(segment);
            }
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
