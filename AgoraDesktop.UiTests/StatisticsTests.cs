using System.Text.Json;
using System.Text.RegularExpressions;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class StatisticsTests
{
    internal static void CheckCatalog()
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("AgoraDesktop.strings.json")!;
        using var catalog = JsonDocument.Parse(stream);
        var languages = UiText.Languages.Select(pair => pair.Code).Except(["system", "en"]).ToArray();
        static IEnumerable<string> Slots(string text) =>
            Regex.Matches(text, @"%(?:[1-9]\$)?[sd]|\{\{\w+\}\}").Select(m => m.Value).Order();
        foreach (var item in catalog.RootElement.EnumerateObject())
        {
            var expected = Slots(item.Name).ToArray();
            foreach (var language in languages)
            {
                if (!item.Value.TryGetProperty(language, out var value) ||
                    string.IsNullOrWhiteSpace(value.GetString()) || !Slots(value.GetString()!).SequenceEqual(expected))
                    throw new InvalidDataException($"Missing translation or placeholder mismatch in {language} for {item.Name}");
            }
        }
        Check(UiText.Format("%1$s: %2$s", "test%2$s", 42) == "test%2$s: 42", "Formatting preserves user placeholders");
        Console.WriteLine($"PASS {catalog.RootElement.EnumerateObject().Count()} entries in {languages.Length} translations");
    }

    public static async Task CheckStatisticsAsync()
    {
        CheckCatalog();
        var today = new DateOnly(2026, 12, 20);
        var days = Enumerable.Range(0, 90).Select(i => new UsageDay(today.AddDays(i - 89), (i % 9 + 1) * 250, 1)).ToArray();
        var stats = UsageStats.Calculate([], today, 90) with { Activity = days.ToDictionary(day => day.Date) };
        var heatmap = UsageCharts.UsageHeatmap(stats, today, today, true, false, _ => { });
        var chart = UsageCharts.UsageBars(days, false);
        var shortChart = UsageCharts.UsageBars(days[^30..], true);
        var summary = new StorageSettings.StorageSummary(false);
        var root = new StackPanel { Margin = new Thickness(20), Spacing = 12,
            Children = { heatmap, chart, shortChart, summary } };
        var host = new Window { Content = root, Width = 480, Height = 800, ShowInTaskbar = false };
        var palette = DesktopPalette.Read("NORDIC", "TONAL_SPOT", true);
        for (int i = 0; i < DesktopPalette.RoleNames.Count; i++)
            host.Resources[DesktopPalette.RoleNames[i]] = new SolidColorBrush(palette[i]);
        host.Background = new SolidColorBrush(palette[0]);
        host.Show();
        void Snapshot(string name)
        {
            if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is not { Length: > 0 } directory) return;
            Directory.CreateDirectory(directory);
            using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(host.Bounds.Size, 1));
            snapshot.Render(host);
            snapshot.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        try
        {
            static async Task WaitFor(Func<bool> ready)
            {
                var deadline = DateTime.UtcNow.AddSeconds(4);
                while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(20);
            }
            await WaitFor(() => Viewport(chart).Offset.X > 0 && Viewport(heatmap).Offset.X > 0);
            host.UpdateLayout();
            static ScrollViewer Viewport(Control c) => c.GetVisualDescendants().OfType<ScrollViewer>().Single();
            static ScrollBar Bar(ScrollViewer v) => v.GetVisualDescendants().OfType<ScrollBar>()
                .Single(b => b.Orientation == Orientation.Horizontal);
            static async Task CheckEdges(ScrollViewer v, bool left, bool right)
            {
                var mask = (LinearGradientBrush)((Control)v.Presenter!).OpacityMask!;
                var stops = mask.GradientStops;
                await WaitFor(() => stops[0].Color.A == (left ? 0 : 255) && stops[^1].Color.A == (right ? 0 : 255));
                Check(Math.Abs(stops[1].Offset * v.Viewport.Width - 24) < .1 &&
                    stops[0].Color.A == (left ? 0 : 255) && stops[^1].Color.A == (right ? 0 : 255),
                    $"{v.Name} edge fades {left}, {right} at {v.Offset.X} ({stops[0].Color.A}, {stops[^1].Color.A})");
            }
            Check(!Bar(Viewport(shortChart)).IsVisible && ((Control)Viewport(shortChart).Presenter!).OpacityMask == null,
                "30 days fit without a thumb or fades");
            foreach (var v in new[] { Viewport(heatmap), Viewport(chart) })
            {
                double end = v.Extent.Width - v.Viewport.Width;
                var bar = Bar(v);
                Check(end > 100 && Math.Abs(v.Offset.X - end) < 1 && bar.IsEffectivelyVisible &&
                    bar.GetVisualDescendants().OfType<Thumb>().Single().Bounds.Width >= 40 && v.OpacityMask == null,
                    $"{v.Name} opens at latest with usable thumb outside mask");
                await CheckEdges(v, true, false);
                if (v.Name == "UsageActivityScroll") Snapshot("stats-latest");
                bar.SetCurrentValue(RangeBase.ValueProperty, end / 2);
                await CheckEdges(v, true, true);
                bar.SetCurrentValue(RangeBase.ValueProperty, 0d);
                await CheckEdges(v, false, true);
            }
            var values = summary.GetVisualDescendants().OfType<MaterialLoadingValue>().ToArray();
            var total = summary.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StorageTotalPlaceholder");
            Check(values.Length == 6 && values.All(v => v.IsLoading) && total.Bounds.Size == new Size(120, 28),
                "Storage first scan shows six placeholder figures");
            var offset = (TranslateTransform)total.Child!.RenderTransform!;
            Snapshot("stats-loading");
            var x = offset.X;
            await WaitFor(() => x != offset.X);
            Check(x != offset.X, "Storage capsule shimmer moves");
            summary.Refresh(false, [512, 1024, 2048, 4096, 8192]);
            await WaitFor(() => !total.IsVisible &&
                !summary.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "StorageTrackPlaceholder"));
            Snapshot("stats-ready");
            Check(!total.IsVisible && values.All(v => !v.IsLoading) &&
                !summary.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "StorageTrackPlaceholder"),
                "Storage figures settle and loading track leaves");
            summary.Refresh(true);
            await WaitFor(() => Math.Abs(summary.Children[1].Opacity - .45) < .01);
            Check(total.IsVisible && values.All(v => v.IsLoading) && Math.Abs(summary.Children[1].Opacity - .45) < .01,
                "Storage refresh preserves and dims the previous distribution");
            var reduced = new StorageSettings.StorageSummary(true);
            var block = reduced.GetLogicalDescendants().OfType<Border>().Single(b => b.Name == "StorageTotalPlaceholder");
            Check(block.Child == null, "Reduced motion has a solid capsule");
            reduced.Refresh(false, [1, 2, 3, 4, 5]);
            Check(!block.IsVisible, "Reduced motion snaps to data");
        }
        finally { host.Close(); }
    }
}
