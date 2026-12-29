using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string TrashAction = "Move to Trash";
    private const string TrashInfo = "This chat will move to Trash on both devices for 30 days. Offline devices will update when they reconnect.\n\n%1$s";
    private const string PurgeInfo = "This permanently deletes the shared chat on both devices. This cannot be undone.\n\n%1$s";
    private const string RemoveInfo = "Remove this chat and its subagents from this device only. Unsynced changes will be lost.";

    private bool IsSharedChat(string? id) => id != null && _peer?.ChatStatus(id).Length > 0;
    private string ChatDeleteLabel(string? id) => IsSharedChat(id) ? Get(TrashAction) : "Delete";
    private string AffectedDevices => Environment.MachineName + " · " + _runtime.Store.NewChatSync.Device;
    private string SharedBranchWarning() =>
        Get("This change will sync to both devices.\n\n%1$s").Replace("%1$s", AffectedDevices);

    private static string PeerTitle(SyncItem item) =>
        string.IsNullOrWhiteSpace(item.Title) ? Get("New Chat") : item.Title;

    private static string ManagedSummary(SyncItem item, PeerSyncService service)
    {
        if (item.Recovery) return item.Preview ?? Get("Save a Local Copy");
        if (item.Evicted) return Get("Reopen on This Device");
        string? detail = item.ClockHold ? Get("Automatic deletion paused. Check device clocks.")
            : item.Deleted > 0 ? Get("Kept until %1$s").Replace("%1$s",
                DateTimeOffset.FromUnixTimeMilliseconds(item.Deleted).AddDays(30).ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : item.OtherTitle;
        return string.Join(" · ", new[] { service.LifecyclePending(item.Root) ? Get("Pending") : null, detail }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private void RenderManagedGroups(StackPanel panel, PeerSyncService service, string pair, IReadOnlyList<SyncItem> items,
        PeerSettingsPresentation view)
    {
        bool Current() => IsPeerPage(view) && _peer == service && _runtime.Store.NewChatSync.Pair == pair;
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
                var row = Page.Row("PeerManaged" + item.Id, PeerTitle(item),
                    ManagedSummary(item, service), icon,
                    async () => { if (Current()) await ShowManagedItemAsync(service, pair, item); }, iconColor: "Muted");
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
                empty.Bind(ForegroundProperty, empty.GetResourceObservable("Error"));
                DockPanel.SetDock(empty, Dock.Right);
                group.Children.Insert(0, new DockPanel { Children = { empty, header } });
                empty.Click += async (_, _) =>
                {
                    if (!Current()) return;
                    string warning = Get("Permanently delete these chats on both devices? Offline devices will update when they reconnect.");
                    if (!await ConfirmDestructiveActionAsync("Delete Permanently?",
                            Get("Shared Trash") + " · " + snapshot.Length + "\n\n" + warning + "\n\n" + AffectedDevices,
                            "Empty Trash", "Cancel") || !Current()) return;
                    try
                    {
                        await service.EmptyTrashAsync(pair, snapshot);
                        await ReloadAsync();
                    }
                    catch (Exception)
                    {
                        if (!Current()) return;
                        Notice(Get("Storage unavailable"));
                        view.RefreshChats?.Invoke();
                    }
                };
            }
            panel.Children.Add(group);
        }
    }

    private async Task<bool> TryTrashSharedChatAsync(string id)
    {
        if (!IsSharedChat(id)) return false;
        if (_peer is not { } peer || _runtime.Store.NewChatSync.Pair is not { } pair) return true;
        try
        {
            var item = (await peer.ManagedChatsAsync(pair)).Single(x => x.Id == id && x.Deleted == 0);
            await ManagePeerChatAsync(peer, pair, item, PeerAction.Trash);
        }
        catch (Exception) { Notice(Get("Storage unavailable")); }
        return true;
    }

    private async Task ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item)
    {
        if (_pageDialog != null || service != _peer || item.Purged || item.Id.Length == 0) return;
        if (!item.Evicted && !item.Recovery && item.Deleted == 0)
        {
            await ShowPeerDetailsAsync(service, item.Id);
            return;
        }
        var dialog = PeerSheet(PeerTitle(item));
        var text = new TextBlock { Text = ManagedSummary(item, service),
            TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21 };
        text.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(PeerCard(text));
        AddPeerActions(dialog, item);
        var close = MaterialControls.DialogAction("Close", "CloseManagedChat");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close);
        dialog.Section.Children.Add(dialog.Footer);
        if (Enum.TryParse<PeerAction>(await OpenPageDialogAsync(dialog, close), out var action))
            await ManagePeerChatAsync(service, pair, item, action);
    }

    private static void AddPeerActions(WebPageDialog dialog, SyncItem item)
    {
        var rows = new List<Control>();
        void Add(PeerAction action, string label, string icon, string description = "")
        {
            bool destructive = action is PeerAction.Purge or PeerAction.Trash or PeerAction.Remove;
            var row = Page.Row("PeerAction" + action, Get(label), description, icon,
                () => dialog.Dismiss(action.ToString()), iconColor: destructive ? "Error" : "Primary");
            if (destructive) row.Bind(ForegroundProperty, row.GetResourceObservable("Error"));
            rows.Add(row);
        }
        if (item.Recovery) Add(PeerAction.Recover, "Save a Local Copy", RoundedIcons.ContentCopy);
        else if (item.Evicted) Add(PeerAction.Reopen, "Reopen on This Device", RoundedIcons.History);
        else if (item.Deleted > 0)
        {
            Add(PeerAction.Restore, "Restore as New Chat", RoundedIcons.History,
                Get("A new shared chat will be created on both devices."));
            Add(PeerAction.Purge, "Delete Permanently", RoundedIcons.Delete);
        }
        else
        {
            if (item.OtherTitle != null)
            {
                Add(PeerAction.Keep, "Keep Current Title", RoundedIcons.Check, item.Title);
                Add(PeerAction.Alternate, "Use Other Title", RoundedIcons.Edit, item.OtherTitle);
            }
            if (item.Paused) Add(PeerAction.Resume, "Resume Sync", RoundedIcons.PlayArrow);
            else Add(PeerAction.Pause, "Pause Sync", "M6 5h4v14H6zm8 0h4v14h-4z");
            Add(PeerAction.Copy, "Save a Local Copy", RoundedIcons.ContentCopy);
            if (!item.Paused) Add(PeerAction.Remove, "Remove from This Device", SettingsSymbols.LinkOff);
            Add(PeerAction.Trash, TrashAction, RoundedIcons.Delete);
        }
        var actions = Page.Group(null, rows.ToArray());
        actions.Margin = new Thickness(24, 16, 24, 0);
        dialog.Section.Children.Add(actions);
    }

    private async Task ManagePeerChatAsync(PeerSyncService service, string pair, SyncItem item, PeerAction action)
    {
        if (service != _peer || pair != _runtime.Store.NewChatSync.Pair) return;
        var confirmation = action switch
        {
            PeerAction.Trash => ("Move to Shared Trash?", TrashInfo, TrashAction),
            PeerAction.Purge => ("Delete Permanently?", PurgeInfo, "Delete Permanently"),
            PeerAction.Remove => ("Remove from This Device?", RemoveInfo, "Remove from This Device"),
            _ => default
        };
        if (confirmation.Item1 != null && !await ConfirmDestructiveActionAsync(confirmation.Item1,
            PeerTitle(item) + "\n\n" + Get(confirmation.Item2).Replace("%1$s", AffectedDevices), confirmation.Item3, "Cancel"))
            return;
        try
        {
            if (IsSubmitting(item.Id)) throw new InvalidOperationException();
            await service.ManageAsync(pair, item, action);
            if ((action is PeerAction.Trash or PeerAction.Remove) && (_agentParent ?? _conversationId) == item.Id)
                SelectConversation(null);
            await ReloadAsync();
        }
        catch (Exception)
        {
            Notice(Get(action == PeerAction.Remove ? RemoveInfo :
                "Could not update sharing. Check that the chat has finished and all files are available."));
        }
    }
}
