using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class DrawerHistory(
    DrawerView view,
    Func<string, CancellationToken, IReadOnlyList<HistoryHit>> find,
    Action<StoredConversation> select, Action closeDrawer, Action<string> notice) : IDisposable
{
    private CancellationTokenSource? pending;
    private long revision;
    private bool disposed;

    internal void Cancel()
    {
        var previous = pending;
        pending = null;
        previous?.Cancel();
    }

    public void Dispose()
    {
        disposed = true;
        Cancel();
    }

    internal async Task SearchAsync(string query, Action updateViewport)
    {
        if (disposed) return;
        long request = ++revision;
        Cancel();
        using var stop = pending = new CancellationTokenSource();
        view.BeginSearch();
        try
        {
            await Task.Delay(200, stop.Token);
            var hits = await Task.Run(() => find(query, stop.Token), stop.Token);
            if (stop.IsCancellationRequested || disposed || view.Query != query) return;
            var entries = new List<DrawerListEntry>();
            var grouped = hits.GroupBy(hit => hit.ConversationId).ToDictionary(group => group.Key, group => group.Take(2).ToArray());
            foreach (string id in grouped.Keys)
                if (view.Page.Catalog.Find(id) is { } item) Add(item, grouped[id]);
            // Keep the desktop's ability to find a conversation by title even if the title
            // does not appear in a message.
            foreach (var item in view.Page.Catalog.Chats)
                if (!grouped.ContainsKey(item.Id) && item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) Add(item, []);
            view.Publish(entries, updateViewport);

            void Add(StoredConversation item, HistoryHit[] matches)
            {
                var row = HistoryRow(item, query, matches);
                // A detached Button has no applied template yet. Measure its labels directly
                // before reserving its slot in the virtualized drawer.
                var content = (StackPanel)row.Content!;
                content.Measure(new Size(Math.Max(180, view.List.Bounds.Width - 24), double.PositiveInfinity));
                entries.Add(new DrawerListEntry($"search:{request}:{item.Id}", content.DesiredSize.Height + 20, () => row));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (disposed || stop.IsCancellationRequested) return;
            view.List.SetRows([]);
            notice(error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(pending, stop)) pending = null;
        }
    }

    private Button HistoryRow(StoredConversation item, string query, IReadOnlyList<HistoryHit> matches)
    {
        var labels = new StackPanel();
        var highlight = new SolidColorBrush(((ISolidColorBrush)view.Host.FindResource("Primary")!).Color, .2);
        TextBlock Label(string value, bool title, string? prefix = null)
        {
            var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = title ? 16 : 12,
                LineHeight = title ? 22 : 16, MaxLines = title ? 1 : 2, FontWeight = title ? FontWeight.Medium : FontWeight.Normal,
                TextWrapping = title ? TextWrapping.NoWrap : TextWrapping.Wrap };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(title ? "OnSurface" : "Muted"));
            if (prefix is not null) text.Inlines!.Add(new Run(prefix + ": "));
            int cursor = 0;
            while (value.IndexOf(query, cursor, StringComparison.OrdinalIgnoreCase) is >= 0 and var at)
            {
                if (cursor < at) text.Inlines!.Add(new Run(value[cursor..at]));
                text.Inlines!.Add(new Run(value.Substring(at, query.Length)) { Background = highlight, FontWeight = FontWeight.Bold });
                cursor = at + query.Length;
            }
            if (cursor < value.Length) text.Inlines!.Add(new Run(value[cursor..]));
            return text;
        }
        labels.Children.Add(Label(item.Title, true));
        foreach (var hit in matches)
        {
            int at = Math.Max(0, hit.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase));
            int start = Math.Max(0, at - 20);
            int end = Math.Min(hit.Text.Length, at + query.Length + 20);
            if (start > 0 && char.IsLowSurrogate(hit.Text[start])) start--;
            if (end < hit.Text.Length && char.IsLowSurrogate(hit.Text[end])) end++;
            var snippet = (start > 0 ? "…" : "") + hit.Text[start..end] + (end < hit.Text.Length ? "…" : "");
            labels.Children.Add(Label(snippet, false, UiText.Get(hit.Role == StoredMessageRole.User ? "User" : "Model")));
        }
        var row = new MaterialButton { Name = "DrawerHistoryResult", Content = labels, Background = Brushes.Transparent, Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 2) };
        row.Click += (_, _) =>
        {
            if (disposed || view.Query != query || view.Page.Catalog.Find(item.Id) is not { } current) return;
            select(current);
            if (view.Host.ClientSize.Width <= 960) closeDrawer();
        };
        return row;
    }
}
