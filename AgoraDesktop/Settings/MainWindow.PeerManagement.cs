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
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow : IPeerConversationActions
{
    private const string TrashAction = "Move to Trash";
    private const string TrashInfo = "This chat will move to Trash on both devices for 30 days. Offline devices will update when they reconnect.\n\n%1$s";
    private const string PurgeInfo = "This permanently deletes the shared chat on both devices. This cannot be undone.\n\n%1$s";
    private const string RemoveInfo = "Remove this chat and its subagents from this device only. Unsynced changes will be lost.";

    private bool IsSharedChat(string? id) => id != null && Peers.Service?.ChatStatus(id).Length > 0;
    private string ChatDeleteLabel(string? id) => IsSharedChat(id) ? Get(TrashAction) : "Delete";
    private string AffectedDevices => Environment.MachineName + " · " + Peers.Policy.Device;
    private string SharedBranchWarning() =>
        Get("This change will sync to both devices.\n\n%1$s").Replace("%1$s", AffectedDevices);

    private Task<string?> ShowPeerDialogAsync(MaterialPageDialog dialog, Control focus) =>
        Peers.Actions.ShowAsync(dialog, () => OpenPageDialogAsync(dialog, focus));

    Task IPeerConversationActions.ShowDetailsAsync(PeerSyncService service, string id) =>
        ShowPeerDetailsAsync(service, id);

    Task IPeerConversationActions.ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item) =>
        Peers.Actions.RunAsync(() => ShowManagedItemAsync(service, pair, item));

    Task IPeerConversationActions.EmptyTrashAsync(PeerSyncService service, string pair, SyncItem[] snapshot,
        PeerSettingsPresentation view) => Peers.Actions.RunAsync(async () =>
    {
        bool Current() => view.Current && service == Peers.Service && view.HasPair(pair);
        string warning = Get("Permanently delete these chats on both devices? Offline devices will update when they reconnect.");
        if (!Current() || !await ConfirmDestructiveActionAsync("Delete Permanently?",
                Get("Shared Trash") + " · " + snapshot.Length + "\n\n" + warning + "\n\n" + AffectedDevices,
                "Empty Trash", "Cancel", ShowPeerDialogAsync)) return;
        try
        {
            await service.EmptyTrashAsync(pair, snapshot);
            if (!Peers.Actions.Closing) await ReloadAsync();
        }
        catch (Exception) when (!Peers.Actions.Closing)
        {
            if (!Current()) return;
            Notice(Get("Storage unavailable"));
            view.RefreshChats?.Invoke();
        }
    });

    private async Task<bool> TryTrashSharedChatAsync(string id)
    {
        if (!IsSharedChat(id)) return false;
        if (Peers.Service is not { } peer || Peers.Policy.Pair is not { } pair) return true;
        var displayed = peer.ChatChoice(id);
        await Peers.Actions.RunAsync(async () =>
        {
            try
            {
                var item = (await peer.ManagedChatsAsync(pair)).Single(x => x.Id == id && x.Deleted == 0);
                if (!Peers.Actions.Closing && peer.ChatChoice(id) == displayed && item.Root == displayed.Root)
                    await ManagePeerChatAsync(peer, pair, item, PeerAction.Trash);
            }
            catch (Exception) when (!Peers.Actions.Closing) { Notice(Get("Storage unavailable")); }
        });
        return true;
    }

    private async Task ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item)
    {
        if (_pageDialog != null || service != Peers.Service || item.Purged || item.Id.Length == 0) return;
        if (!item.Evicted && !item.Recovery && item.Deleted == 0)
        {
            await ShowDetailsCoreAsync(service, item.Id);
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
        if (Enum.TryParse<PeerAction>(await ShowPeerDialogAsync(dialog, close), out var action))
            await ManagePeerChatAsync(service, pair, item, action);
    }

    private static void AddPeerActions(MaterialPageDialog dialog, SyncItem item)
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
        if (service != Peers.Service || pair != Peers.Policy.Pair) return;
        var confirmation = action switch
        {
            PeerAction.Trash => ("Move to Shared Trash?", TrashInfo, TrashAction),
            PeerAction.Purge => ("Delete Permanently?", PurgeInfo, "Delete Permanently"),
            PeerAction.Remove => ("Remove from This Device?", RemoveInfo, "Remove from This Device"),
            _ => default
        };
        if (confirmation.Item1 != null && !await ConfirmDestructiveActionAsync(confirmation.Item1,
            PeerTitle(item) + "\n\n" + Get(confirmation.Item2).Replace("%1$s", AffectedDevices), confirmation.Item3, "Cancel", ShowPeerDialogAsync))
            return;
        try
        {
            if (IsSubmitting(item.Id)) throw new InvalidOperationException();
            await service.ManageAsync(pair, item, action);
            if (Peers.Actions.Closing) return;
            if ((action is PeerAction.Trash or PeerAction.Remove) && (_agentParent ?? _conversationId) == item.Id)
                SelectConversation(null);
            await ReloadAsync();
        }
        catch (Exception) when (!Peers.Actions.Closing)
        {
            Notice(Get(action == PeerAction.Remove ? RemoveInfo :
                "Could not update sharing. Check that the chat has finished and all files are available."));
        }
    }
}
