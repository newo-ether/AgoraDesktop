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

public partial class MainWindow
{
    private CancellationTokenSource? _drawerHistoryStop;
    private long _drawerHistoryRevision;

    private async void SearchDrawerHistory(string query)
    {
        long revision = ++_drawerHistoryRevision;
        _drawerHistoryStop?.Cancel();
        using var stop = _drawerHistoryStop = new CancellationTokenSource();
        SearchEmpty.IsVisible = false;
        try
        {
            await Task.Delay(200, stop.Token);
            var hits = await Task.Run(() => _runtime.SearchDrawerMessages(query, stop.Token), stop.Token);
            if (stop.IsCancellationRequested || _windowClosed || ConversationSearch.Text?.Trim() != query) return;
            var entries = new List<WebDrawerEntry>();
            var grouped = hits.GroupBy(hit => hit.ConversationId).ToDictionary(group => group.Key, group => group.Take(2).ToArray());
            var catalog = _conversations.ToDictionary(item => item.Id);
            foreach (string id in grouped.Keys)
                if (catalog.TryGetValue(id, out var item)) Add(item, grouped[id]);
            // Keep the desktop's ability to find a conversation by title even if the title
            // does not appear in a message.
            foreach (var item in _conversations)
                if (!grouped.ContainsKey(item.Id) && item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) Add(item, []);
            ConversationList.SetRows(entries);
            UpdateDrawerViewport();
            SearchEmpty.IsVisible = entries.Count == 0 && _conversationSearchExpanded;

            void Add(StoredConversation item, HistoryHit[] matches)
            {
                var row = DrawerHistoryRow(item, query, matches);
                // A detached Button has no applied template yet. Measure its labels directly
                // before reserving its slot in the virtualized drawer.
                var content = (StackPanel)row.Content!;
                content.Measure(new Size(Math.Max(180, ConversationList.Bounds.Width - 24), double.PositiveInfinity));
                entries.Add(new WebDrawerEntry($"search:{revision}:{item.Id}", content.DesiredSize.Height + 20, () => row));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_windowClosed || stop.IsCancellationRequested) return;
            ConversationList.SetRows([]);
            Notice(error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_drawerHistoryStop, stop)) _drawerHistoryStop = null;
        }
    }

    private Button DrawerHistoryRow(StoredConversation item, string query, IReadOnlyList<HistoryHit> matches)
    {
        var labels = new StackPanel();
        var highlight = new SolidColorBrush(((ISolidColorBrush)this.FindResource("Primary")!).Color, .2);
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
        var row = new Button { Name = "DrawerHistoryResult", Content = labels, Background = Brushes.Transparent, Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 2), Classes = { "preview" } };
        row.Click += (_, _) =>
        {
            if (ConversationSearch.Text?.Trim() != query || _conversations.FirstOrDefault(c => c.Id == item.Id) is not { } current) return;
            SelectConversation(current);
            if (ClientSize.Width <= 960) CloseDrawer();
        };
        return row;
    }
}
