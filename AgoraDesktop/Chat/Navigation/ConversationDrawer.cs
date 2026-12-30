using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class ConversationDrawer(
    DrawerView view, DrawerHistory history, Action<StoredConversation> select, Action<StoredConversation, Control> menu,
    Func<string, string?> indicator, Action viewportChanged, Action fade) : IDisposable
{
    private readonly Dictionary<string, Border> headings = new();
    private bool disposed;

    public void Dispose()
    {
        disposed = true;
        view.List.KeyDown -= Navigate;
        history.Dispose();
    }

    internal void Render()
    {
        if (disposed) return;
        var entries = new List<DrawerListEntry>();
        string query = view.Query;
        view.List.PlacementEnabled = query.Length == 0 && !view.Page.Reduced;
        if (query.Length > 0)
        {
            _ = history.SearchAsync(query, UpdateViewport);
            return;
        }
        history.Cancel();
        var chats = view.Page.Catalog.Chats;
        var pinned = chats.Where(DrawerCommands.IsPinned).ToArray();
        var ordinary = chats.Where(value => !DrawerCommands.IsPinned(value)).ToArray();
        void Heading(string title)
        {
            if (!headings.TryGetValue(title, out var heading))
            {
                var text = new TextBlock { Text = title, FontSize = 14, LineHeight = 24, FontWeight = FontWeight.Medium };
                text.Bind(TextBlock.ForegroundProperty, view.Host.GetResourceObservable("Muted"));
                heading = new Border { Height = 36, Padding = new Thickness(16, 8, 16, 4), Child = text };
                headings.Add(title, heading);
            }
            entries.Add(new("heading:" + title, 36, () => heading));
        }
        if (pinned.Length > 0) Heading(UiText.Get("Pinned"));
        foreach (var conversation in pinned.Concat(ordinary))
        {
            if (pinned.Length > 0 && ordinary.Length > 0 && conversation.Id == ordinary[0].Id)
                Heading(UiText.Get("Conversations"));
            var item = conversation;
            entries.Add(new(item.Id, 44, () =>
            {
                string id = item.Id;
                var row = new ConversationRow(id,
                    () => { if (view.Page.Catalog.Find(id) is { } current) select(current); },
                    anchor => { if (view.Page.Catalog.Find(id) is { } current) menu(current, anchor); },
                    view.Page.Reduced);
                return row;
            }));
        }
        view.Publish(entries, UpdateViewport);
        fade();
    }

    internal void UpdateViewport()
    {
        if (disposed) return;
        view.List.SetViewport(Math.Max(0, view.Scroll.Offset.Y - view.List.Bounds.Y), view.Scroll.Viewport.Height);
        var page = view.Page;
        foreach (var row in view.List.Children.OfType<ConversationRow>())
            if (page.Catalog.Find(row.Tag as string) is { } conversation)
                row.Update(conversation.Title, conversation.Id == page.Selected,
                    page.Catalog.FamilyActive(conversation.Id), conversation.HasUnreadGeneration,
                    indicator(conversation.Id));
        viewportChanged();
    }

    internal void Navigate(object? sender, KeyEventArgs e)
    {
        if (view.Query.Length != 0 || e.Key is not (Key.Home or Key.End or Key.Up or Key.Down)) return;
        var chats = view.Page.Catalog.Chats;
        var rows = chats.Where(DrawerCommands.IsPinned).Concat(chats.Where(value => !DrawerCommands.IsPinned(value))).ToArray();
        var focused = e.Source as ConversationRow ?? (e.Source as Visual)?.GetVisualAncestors().OfType<ConversationRow>().FirstOrDefault();
        int current = Array.FindIndex(rows, row => row.Id == (string?)focused?.Tag);
        int target = e.Key == Key.Home ? 0 : e.Key == Key.End ? rows.Length - 1 : current + (e.Key == Key.Up ? -1 : 1);
        if (target < 0 || target >= rows.Length || !view.List.TryGetTop(rows[target].Id, out double top)) return;
        e.Handled = true;
        SmoothScroll.Stop(view.Scroll);
        view.Scroll.Offset = new Vector(0, Math.Max(0, view.List.Bounds.Y + top - view.Scroll.Viewport.Height / 2 + 22));
        UpdateViewport();
        string id = rows[target].Id;
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed) view.List.Children.OfType<ConversationRow>()
                .FirstOrDefault(row => (string?)row.Tag == id)?.Row.Focus(NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
    }
}
