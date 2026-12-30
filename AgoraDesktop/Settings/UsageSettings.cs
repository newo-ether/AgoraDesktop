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
using static AgoraDesktop.UsageCharts;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class UsageSettings(UsageLedger ledger, Func<DesktopModelNames> modelNames, ISettingsSurface surface)
{
    public void Render(Page page)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        int[] periods = [7, 30, 90, 0];
        int period = 0, metric = 0;
        var selected = today;
        IReadOnlyList<UsageEntry>? rows = null;
        var stats = UsageStats.Calculate([], today, 7);
        ContentCrossfade Crossfade(int ms) => new(durationMs: surface.ReducedMotion ? 0 : ms);
        var activity = Crossfade(240);
        var overview = new ContentControl();
        var totals = new ContentControl();
        var chart = Crossfade(200);
        var models = new ContentControl();
        double[]? previousShares = null;
        DesktopPillTabs? metrics = null, range = null;
        metrics = new DesktopPillTabs([Get("Tokens"), Get("Requests")], "UsageMetric", surface.ReducedMotion, i =>
        {
            metric = i; metrics!.Select(i); ShowActivity();
        });
        range = new DesktopPillTabs([Get("7 days"), Get("30 days"), Get("90 days"), Get("All")], "UsageRange", surface.ReducedMotion, i =>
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

        void ShowActivity() => activity.Update(UsageHeatmap(stats, today, selected, metric == 0, surface.ReducedMotion, d => selected = d));
        void ShowPeriod()
        {
            bool loaded = rows is not null;
            stats = UsageStats.Calculate(rows ?? [], today, periods[period]);
            totals.Content = StatGrid(surface.ReducedMotion,
                (RoundedIcons.Upload, "Input", loaded ? StatCount(stats.Input) : null),
                (RoundedIcons.Download, "Output", loaded ? StatCount(stats.Output) : null),
                (SettingsSymbols.Cached, "Cached Input", loaded ? StatCount(stats.Cached) : null),
                (SettingsSymbols.Percent, "Cache Hit Rate", loaded ? stats.HitRate is { } hit ? $"{hit * 100:F1}%" : "—" : null));
            chart.Update(UsageBars(stats.Days, surface.ReducedMotion));
            var shares = new StackPanel { Spacing = 16, Name = "UsageModelShares" };
            var totalLabel = StatText(Get("Total Tokens"), 11, "Muted");
            totalLabel.FontWeight = FontWeight.Normal;
            totalLabel.LetterSpacing = .4;
            if (!loaded)
            {
                // ShareGroup while shares == null: 112x30 total, a full-width shimmer track and
                // a 160x14 legend placeholder.
                var totalPlaceholder = MaterialShimmer.Placeholder(112, 30, surface.ReducedMotion, "UsageTotalPlaceholder");
                totalPlaceholder.Margin = new Thickness(0, 2);
                shares.Children.Add(new StackPanel { Spacing = 2, Children = { totalLabel, totalPlaceholder } });
                shares.Children.Add(EmptyTrack(surface.ReducedMotion));
                shares.Children.Add(MaterialShimmer.Placeholder(160, 14, surface.ReducedMotion, "UsageModelsPlaceholder"));
                models.Content = shares;
                return;
            }
            var sum = stats.Models.Sum(m => m.Tokens);
            shares.Children.Add(new StackPanel { Spacing = 2, Children =
                { totalLabel, StatText(StatCount(sum), 28, bold: true) } });
            long Weight(UsageModel model) => sum > 0 ? model.Tokens : model.Requests;
            var denominator = Math.Max(1, stats.Models.Sum(Weight));
            var names = modelNames();
            bool more = stats.Models.Length > 6;
            var items = stats.Models.Take(more ? 5 : 6).Select(m => (Label: names.Label(m.Model), Size: Weight(m))).ToList();
            if (more) items.Add((Get("Other"), stats.Models.Skip(5).Sum(Weight)));
            if (items.Count == 0) shares.Children.Add(EmptyTrack(surface.ReducedMotion));
            else shares.Children.Add(Breakdown(items.Select(part =>
                (part.Label, part.Size, $"{StatCount(part.Size)} · {(part.Size * 100d / denominator).ToString("F1", UsageCulture())}%"))
                .ToArray(), 16, more, previousShares));
            previousShares = surface.ReducedMotion ? null : items.Select(part => (double)part.Size / denominator).ToArray();
            models.Content = shares;
        }
        // StatsCardContent renders a null figure through StatsPlaceholder(72, 24).
        overview.Content = StatGrid(surface.ReducedMotion,
            (SettingsSymbols.DataUsage, "Total Tokens", null),
            (SettingsSymbols.SwapHoriz, "Requests", null),
            (SettingsSymbols.LocalFireDepartment, "Current Streak", null),
            (SettingsSymbols.EmojiEvents, "Longest Streak", null));
        ShowPeriod();
        ShowActivity();

        int revision = 0;
        int attachment = 0;
        Action? subscription = null;
        bool Current() => subscription != null && surface.IsCurrent(page);
        // Ledger writes arrive in bursts. Do not replace the chart under a pointer on each row.
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        debounce.Tick += (_, _) => { debounce.Stop(); Refresh(); };
        async void Refresh()
        {
            if (!Current()) return;
            int version = ++revision;
            try
            {
                var result = await Task.Run(ledger.Read);
                if (revision != version || !Current()) return;
                rows = result;
                ShowPeriod();
                ShowActivity();
                string Days(int days) => days + " " + Get(days == 1 ? "day" : "days");
                overview.Content = StatGrid(surface.ReducedMotion,
                    (SettingsSymbols.DataUsage, "Total Tokens", StatCount(stats.Total)),
                    (SettingsSymbols.SwapHoriz, "Requests", StatCount(stats.Requests)),
                    (SettingsSymbols.LocalFireDepartment, "Current Streak", Days(stats.Streak)),
                    (SettingsSymbols.EmojiEvents, "Longest Streak", Days(stats.Longest)));
                if (ledger.WriteError is { } error) surface.Notice(error.Message);
            }
            catch (Exception error) { if (Current() && version == revision) surface.Notice(error.Message); }
        }
        page.AttachedToVisualTree += (_, _) =>
        {
            if (subscription != null) return;
            var generation = ++attachment;
            void Changed() => Dispatcher.UIThread.Post(() =>
            {
                if (!Current() || generation != attachment) return;
                debounce.Stop();
                debounce.Start();
            });
            subscription = Changed;
            ledger.Changed += subscription;
            Refresh();
        };
        page.DetachedFromVisualTree += (_, _) =>
        {
            if (subscription != null) ledger.Changed -= subscription;
            subscription = null;
            debounce.Stop();
            revision++;
        };
    }
}
