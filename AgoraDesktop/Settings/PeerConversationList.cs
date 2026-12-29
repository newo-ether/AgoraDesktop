using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal interface IPeerConversationActions
{
    Task ShowDetailsAsync(PeerSyncService service, string id);
    Task ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item);
    Task EmptyTrashAsync(PeerSyncService service, string pair, SyncItem[] snapshot, PeerSettingsPresentation view);
}

internal sealed class PeerConversationList(PeerSyncService service, PeerSettingsPresentation view,
    IPeerConversationActions actions, Func<IReadOnlyList<StoredConversation>> readCatalog)
{
    private enum PeerScope { Local, Full }

    public void Render(Page page)
    {
        var managed = new StackPanel { Spacing = 24, IsVisible = false };
        page.Body.Children.Add(managed);
        var search = new MaterialSearchField("PeerFilter", view.Filter, "Search conversations...", true, "Clear search");
        AutomationProperties.SetName(search.Input, Get("Search"));
        var list = new WebDrawerList { Name = "PeerChatList", PlacementEnabled = !view.Surface.ReducedMotion };
        var group = Page.Group("Conversations", search, list);
        page.Body.Children.Add(group);
        var shared = new HashSet<string>();
        var pair = view.Pair;
        StoredConversation[]? chats = null;
        var busy = new HashSet<string>();
        int generation = 0;
        bool sharedOnly = pair != null && view.SharedOnlyPair == pair;
        var filter = new MaterialSelectionPill(Get("Shared only"), view.Surface.ReducedMotion)
        {
            Name = "PeerSharedOnly", IsEnabled = false, MinHeight = 34,
            Margin = new Thickness(0, 4, 8, 8), HorizontalAlignment = HorizontalAlignment.Right
        };
        filter.SetSelected(sharedOnly);
        filter.Click += (_, _) =>
        {
            if (!view.Current || chats == null) return;
            sharedOnly = !sharedOnly;
            view.SharedOnlyPair = sharedOnly ? pair : null;
            filter.SetSelected(sharedOnly);
            filter.IsEnabled = sharedOnly || chats.Any(c => shared.Contains(c.Id));
            Draw();
        };
        var heading = (TextBlock)group.Children[0];
        heading.TextWrapping = TextWrapping.Wrap;
        group.Children.RemoveAt(0);
        DockPanel.SetDock(filter, Dock.Right);
        group.Children.Insert(0, new DockPanel { Children = { filter, heading } });
        bool atEnd = false;
        PeerScope Scope(string id) => shared.Contains(id) ? PeerScope.Full : PeerScope.Local;
        string Status(string id) => shared.Contains(id) ? PeerStateLabel(service.Details(id)) : "On this device";
        async Task Refresh()
        {
            if (!view.Current) return;
            int current = ++generation;
            bool Latest() => view.Current && current == generation && view.HasPair(pair);
            try
            {
                if (pair == null || !view.HasPair(pair)) return;
                var result = await Task.Run(() => (Ids: service.Shared().Keys.ToHashSet(),
                    Chats: readCatalog()));
                if (!Latest()) return;
                var records = await service.ManagedChatsAsync(pair);
                if (!Latest()) return;
                RenderManagedGroups(managed, pair, records);
                shared = result.Ids;
                chats = result.Chats.Where(c => SqliteConversationStore.AgentParent(c) == null)
                    .OrderByDescending(c => c.LastUpdated).ToArray();
                int count = chats.Count(c => shared.Contains(c.Id));
                filter.SetLabel(Get("Shared only") + " · " + count);
                filter.IsEnabled = count != 0 || sharedOnly;
                Draw();
            }
            catch (Exception) { if (Latest()) view.Surface.Notice(Get("Storage unavailable")); }
        }
        void Draw()
        {
            if (!view.Current || chats == null) return;
            var query = view.Filter.Trim();
            var items = chats.Where(c => (!sharedOnly || shared.Contains(c.Id)) &&
                (c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                 c.Id.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
            var rows = items.Select((chat, index) =>
            {
                string title = string.IsNullOrWhiteSpace(chat.Title) ? Get("New Chat") : chat.Title;
                var scope = Scope(chat.Id);
                var displayed = service.ChatChoice(chat.Id);
                bool enabled = displayed.Enabled;
                async Task ChangeShare()
                {
                    if (!view.Current || !view.HasPair(pair) ||
                        pair == null || scope != Scope(chat.Id) || !busy.Add(chat.Id)) return;
                    try
                    {
                        view.RefreshLabels?.Invoke();
                        await service.ChangeChatAsync(pair, displayed);
                        await Refresh();
                    }
                    catch (SyncScopeChangedException) { if (view.Current) await Refresh(); }
                    catch (Exception) when (!view.Actions.Closing)
                    {
                        if (view.Current) view.Surface.Notice(Get("Could not update sharing. Check that the chat has finished and all files are available."));
                    }
                    finally
                    {
                        busy.Remove(chat.Id);
                        if (view.Current) view.RefreshLabels?.Invoke();
                    }
                }
                var corners = Page.GroupCorners(index + 1, items.Length + 1);
                return new WebDrawerEntry($"{chat.Id}:{scope}:{enabled}:{displayed.Revision}:{index}:{corners}:{title}", 74, () =>
                {
                    string name = "PeerShare" + index;
                    string status = Status(chat.Id);
                    Button? details = null;
                    if (scope == PeerScope.Full)
                    {
                        var info = SettingsControls.Glyph(RoundedIcons.Info);
                        info.Opacity = 0.65;
                        details = MaterialControls.IconButton(name + "Details", Get("Sync Details"), info, 44);
                        details.Click += async (_, e) =>
                        {
                            e.Handled = true;
                            if (details.IsLoaded && view.Current && view.HasPair(pair) && service.ChatChoice(chat.Id) == displayed)
                                await actions.ShowDetailsAsync(service, chat.Id);
                        };
                    }
                    // The visible value and the action refer to the same catalog
                    // revision. A remount during a write inherits its busy state.
                    ToggleButton? action = null;
                    Task ToggleShare() => action is { IsLoaded: true } ? view.Actions.RunAsync(ChangeShare) : Task.CompletedTask;
                    action = Page.SwitchAsync(name, title, PeerSubtitle(status), SettingsSymbols.ChatBubbleOutline,
                            () => enabled, ToggleShare, translate: false, action: details, iconColor: "Muted");
                    action.IsEnabled = !busy.Contains(chat.Id);
                    action.Tag = chat.Id;
                    UpdatePeerSubtitle(action, status);
                    action.CornerRadius = corners;
                    if (action.Content is Control content)
                        foreach (var text in content.GetVisualDescendants().OfType<TextBlock>())
                        {
                            text.MaxLines = 1;
                            text.TextTrimming = TextTrimming.CharacterEllipsis;
                        }
                    return new Border { Child = action, Padding = new Thickness(0, 0, 0, 2) };
                });
            }).ToList();
            if (rows.Count == 0)
                rows.Add(new WebDrawerEntry("empty", 74, () =>
                {
                    var empty = Page.Empty("PeerEmpty", Get("Conversations"), Get("No conversations found"),
                        SettingsSymbols.ChatBubbleOutline, iconColor: "Muted");
                    empty.CornerRadius = Page.GroupCorners(1, 2);
                    return empty;
                }));
            list.SetRows(rows);
            view.RefreshLabels?.Invoke();
        }
        void ViewportChanged(object? sender, ScrollChangedEventArgs args)
        {
            if (!view.Current) return;
            double top = page.Viewport.Offset.Y;
            double height = page.Viewport.Viewport.Height;
            list.SetViewport(Math.Max(0, top - page.Body.Margin.Top - group.Bounds.Y - list.Bounds.Y), height);
            bool bottom = top > 0 && top + height >= page.Viewport.Extent.Height - 1;
            if (!atEnd && bottom) view.RefreshChats?.Invoke();
            atEnd = bottom;
        }
        page.Viewport.ScrollChanged += ViewportChanged;
        list.DetachedFromVisualTree += (_, _) => page.Viewport.ScrollChanged -= ViewportChanged;
        search.Input.TextChanged += (_, _) =>
        {
            if (!view.Current) return;
            view.Filter = search.Input.Text ?? "";
            Draw();
        };
        view.RefreshLabels = () =>
        {
            foreach (var container in list.Children.OfType<Border>())
                if (container.Child is Button { Tag: string id } row)
                {
                    row.IsEnabled = !busy.Contains(id);
                    UpdatePeerSubtitle(row, Status(id));
                }
        };
        view.RefreshChats = () => _ = view.Actions.RunAsync(Refresh);
        view.RefreshChats();
    }

    private void RenderManagedGroups(StackPanel panel, string pair, IReadOnlyList<SyncItem> items)
    {
        bool Current() => view.Current && view.HasPair(pair);
        panel.Children.Clear();
        Add("Recovered Changes", RoundedIcons.History, x => x.Recovery);
        Add("Conflicting Titles", RoundedIcons.Edit, x => x.OtherTitle != null && !x.Evicted && x.Deleted == 0);
        Add("Removed from This Device", SettingsSymbols.ChatBubbleOutline, x => x.Evicted && x.Deleted == 0);
        Add("Shared Trash", RoundedIcons.Delete, x => !x.Purged && !x.Recovery && x.Deleted > 0 && x.Id.Length > 0);
        panel.IsVisible = panel.Children.Count != 0;

        void Add(string section, string icon, Func<SyncItem, bool> matches)
        {
            var snapshot = items.Where(matches).OrderByDescending(x => x.Deleted).ToArray();
            if (snapshot.Length == 0) return;
            var rows = snapshot.Select(item =>
            {
                Button? row = null;
                row = Page.Row("PeerManaged" + item.Id, PeerTitle(item),
                    ManagedSummary(item, service), icon,
                    async () => { if (row is { IsLoaded: true } && Current()) await actions.ShowManagedItemAsync(service, pair, item); }, iconColor: "Muted");
                row.IsHitTestVisible = row.Focusable = item.Id.Length > 0 && !item.Purged;
                return row;
            }).ToArray();
            var group = Page.Group(section, rows);
            if (section == "Shared Trash")
            {
                var header = (TextBlock)group.Children[0];
                group.Children.RemoveAt(0);
                header.Text += " · " + snapshot.Length;
                header.TextWrapping = TextWrapping.Wrap;
                var empty = MaterialControls.DialogAction("Empty Trash", "PeerEmptyTrash");
                empty.Bind(Button.ForegroundProperty, empty.GetResourceObservable("Error"));
                DockPanel.SetDock(empty, Dock.Right);
                group.Children.Insert(0, new DockPanel { Children = { empty, header } });
                empty.Click += async (_, _) =>
                {
                    if (!empty.IsLoaded || !Current()) return;
                    await actions.EmptyTrashAsync(service, pair, snapshot, view);
                };
            }
            panel.Children.Add(group);
        }
    }
}
