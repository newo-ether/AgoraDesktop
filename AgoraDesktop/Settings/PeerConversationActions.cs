using Avalonia.Threading;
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

internal sealed class PeerConversationActions(
    PeerWindowSession Peers, ISettingsSurface surface, ChatComposer ComposerHost,
    Func<MaterialPageDialog?> currentDialog, Func<bool> composerLocked, Func<string, bool> IsSubmitting,
    Func<StoredConversation, string?> taskSource, Func<string> selection, Action clearSelection,
    Func<Task> ReloadAsync, Action UpdateDrawerSyncLabels) : IPeerConversationActions
{
    private const string TrashAction = "Move to Trash";
    private const string TrashInfo = "This chat will move to Trash on both devices for 30 days. Offline devices will update when they reconnect.\n\n%1$s";
    private const string PurgeInfo = "This permanently deletes the shared chat on both devices. This cannot be undone.\n\n%1$s";
    private const string RemoveInfo = "Remove this chat and its subagents from this device only. Unsynced changes will be lost.";

    internal bool IsSharedChat(string? id) => id != null && Peers.Service?.ChatStatus(id).Length > 0;
    internal string ChatDeleteLabel(string? id) => IsSharedChat(id) ? Get(TrashAction) : "Delete";
    private string AffectedDevices => Environment.MachineName + " · " + Peers.Policy.Device;
    internal string SharedBranchWarning() =>
        Get("This change will sync to both devices.\n\n%1$s").Replace("%1$s", AffectedDevices);

    private Task<string?> ShowPeerDialogAsync(MaterialPageDialog dialog, Control focus) =>
        Peers.Actions.ShowAsync(dialog, () => surface.ShowAsync(dialog, focus));

    Task IPeerConversationActions.ShowDetailsAsync(PeerSyncService service, string id) =>
        ShowPeerDetailsAsync(service, id);

    Task IPeerConversationActions.ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item) =>
        Peers.Actions.RunAsync(() => ShowManagedItemAsync(service, pair, item));

    Task IPeerConversationActions.EmptyTrashAsync(PeerSyncService service, string pair, SyncItem[] snapshot,
        PeerSettingsPresentation view) => Peers.Actions.RunAsync(async () =>
    {
        bool Current() => view.Current && service == Peers.Service && view.HasPair(pair);
        string warning = Get("Permanently delete these chats on both devices? Offline devices will update when they reconnect.");
        if (!Current() || !await surface.ConfirmAsync("Delete Permanently?",
                Get("Shared Trash") + " · " + snapshot.Length + "\n\n" + warning + "\n\n" + AffectedDevices,
                "Empty Trash", ShowPeerDialogAsync)) return;
        try
        {
            await service.EmptyTrashAsync(pair, snapshot);
            if (!Peers.Actions.Closing) await ReloadAsync();
        }
        catch (Exception) when (!Peers.Actions.Closing)
        {
            if (!Current()) return;
            surface.Notice(Get("Storage unavailable"));
            view.RefreshChats?.Invoke();
        }
    });

    internal async Task<bool> TryTrashSharedChatAsync(string id)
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
            catch (Exception) when (!Peers.Actions.Closing) { surface.Notice(Get("Storage unavailable")); }
        });
        return true;
    }

    private async Task ShowManagedItemAsync(PeerSyncService service, string pair, SyncItem item)
    {
        if (currentDialog() != null || service != Peers.Service || item.Purged || item.Id.Length == 0) return;
        if (!item.Evicted && !item.Recovery && item.Deleted == 0)
        {
            await ShowDetailsCoreAsync(service, item.Id);
            return;
        }
        var dialog = PeerSheet(PeerTitle(item));
        var text = new TextBlock { Text = ManagedSummary(item, service),
            TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21 };
        text.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, ComposerHost.GetResourceObservable("Muted"));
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
            if (destructive) row.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, row.GetResourceObservable("Error"));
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
        if (confirmation.Item1 != null && !await surface.ConfirmAsync(confirmation.Item1,
            PeerTitle(item) + "\n\n" + Get(confirmation.Item2).Replace("%1$s", AffectedDevices), confirmation.Item3, ShowPeerDialogAsync))
            return;
        try
        {
            if (IsSubmitting(item.Id)) throw new InvalidOperationException();
            await service.ManageAsync(pair, item, action);
            if (Peers.Actions.Closing) return;
            if ((action is PeerAction.Trash or PeerAction.Remove) && selection() == item.Id)
                clearSelection();
            await ReloadAsync();
        }
        catch (Exception) when (!Peers.Actions.Closing)
        {
            surface.Notice(Get(action == PeerAction.Remove ? RemoveInfo :
                "Could not update sharing. Check that the chat has finished and all files are available."));
        }
    }

    private const string ReviewNewChat = "Review sync";

    internal IEnumerable<MaterialMenuItem> SyncMenuEntries(StoredConversation? chat, bool enabled, bool drawer = false)
    {
        var editor = ComposerHost.Session;
        var policy = editor.Policy;
        if (chat == null)
        {
            if (editor.Owner != "new-chat") yield break;
            string choice = policy.Choice(editor.Draft);
            if (policy.Pair == null && choice.Length == 0) yield break;
            bool sharing = choice.Length != 0;
            yield return new("NewChatSync", Get(policy.Allows(choice) ? "Sync Chat" : "On this device"), SettingsSymbols.SyncDesktop,
                () =>
                {
                    if (!editor.Current || composerLocked() || Peers.Actions.Closing ||
                        !ReferenceEquals(policy, editor.Policy)) return;
                    try
                    {
                        // Read the draft live: a kept-open menu can be clicked
                        // again, and the snapshot above would replay the first choice.
                        editor.ChooseSync(policy.Choice(editor.Draft).Length != 0 ? "" : policy.DraftKey!);
                    }
                    catch (SyncScopeChangedException) { surface.Notice(Get(ReviewNewChat)); }
                    catch (Exception) { surface.Notice(Get("Storage unavailable")); }
                }, enabled && (sharing || policy.Enabled),
                ReadChecked: () => editor.Current &&
                    policy.Choice(editor.Draft).Length != 0 && policy.Allows(policy.Choice(editor.Draft)),
                KeepOpen: true,
                SupportingText: _ => !policy.Allows(policy.Choice(editor.Draft)) ? Get("Sync blocked")
                    : policy.Enabled ? policy.Device! : Get("Paused"));
            yield break;
        }
        if (policy.Pair == null || Peers.Service is not { } peer || SqliteConversationStore.AgentParent(chat) != null || taskSource(chat) != null) yield break;
        var displayed = peer.ChatChoice(chat.Id);
        bool shared = displayed.Root != null;
        bool busy = false;
        Task ChangeAsync() => Peers.Actions.RunAsync(async () =>
        {
            if (busy || Peers.Service != peer || !drawer && !editor.Current ||
                ComposerHost.Session.Policy.Pair != policy.Pair) return;
            busy = true;
            try
            {
                await peer.ChangeChatAsync(policy.Pair, displayed, drawer);
                if (!Peers.Actions.Closing) UpdateDrawerSyncLabels();
            }
            catch (Exception) when (!Peers.Actions.Closing)
            {
                surface.Notice(Get("Could not update sharing. Check that the chat has finished and all files are available."));
            }
            finally
            {
                displayed = peer.ChatChoice(chat.Id);
                busy = false;
            }
        });
        yield return new("ConversationSync", Get(drawer && shared ? "Stop Sync" : "Sync Chat"),
            drawer && shared ? "M2.8 1.4 1.4 2.8 5 6.4A8 8 0 0 0 4 12H1l4 4 4-4H6q0-2 .5-4L16 17.5Q14 19 12 18v2q3 0 5.5-1.1l3.7 3.7 1.4-1.4zM12 4v2a6 6 0 0 1 6 6h-3l4 4 4-4h-3a8 8 0 0 0-8-8Z" : SettingsSymbols.SyncDesktop,
            () => _ = ChangeAsync(), enabled, ReadChecked: drawer ? null : () => displayed.Enabled,
            SupportingText: drawer ? null : _ => policy.Device!,
            KeepOpen: !drawer, ExecuteAsync: drawer ? null : ChangeAsync);
        if (drawer && shared)
            yield return new("ConversationSyncDetails", Get("Sync Details"), RoundedIcons.Info,
                async () => await ShowPeerDetailsAsync(peer, chat.Id));
    }

    private MaterialBottomSheet PeerSheet(string title)
    {
        var sheet = new MaterialBottomSheet("Sync Details", surface.ReducedMotion);
        sheet.Heading.Text = title;
        sheet.Heading.TextWrapping = TextWrapping.Wrap;
        sheet.Heading.MaxLines = 2;
        sheet.Heading.TextTrimming = TextTrimming.CharacterEllipsis;
        sheet.Footer.Margin = new Thickness(24, 16, 24, 0);
        return sheet;
    }

    private static Border PeerCard(Control content)
    {
        var card = new Border { Name = "PeerSummaryCard", Margin = new Thickness(24, 0),
            Padding = new Thickness(16, 12), CornerRadius = new CornerRadius(16), Child = content };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceHigh"));
        return card;
    }

    private Task ShowPeerDetailsAsync(PeerSyncService service, string id) =>
        Peers.Actions.RunAsync(() => ShowDetailsCoreAsync(service, id));

    private async Task ShowDetailsCoreAsync(PeerSyncService service, string id)
    {
        if (Peers.Actions.Closing || currentDialog() != null || service != Peers.Service || ComposerHost.Session.Policy.Pair is not { } pair) return;
        SyncItem item;
        try { item = (await service.ManagedChatsAsync(pair)).Single(x => x.Id == id); }
        catch (Exception) { if (!Peers.Actions.Closing) surface.Notice(Get("Storage unavailable")); return; }
        if (Peers.Actions.Closing || currentDialog() != null || service != Peers.Service || item.Deleted > 0 || item.Evicted ||
            ComposerHost.Session.Policy.Pair != pair || service.Details(id) == null) return;
        var dialog = PeerSheet(PeerTitle(item));
        var device = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
            Margin = new Thickness(0, 0, 16, 0) };
        device.Children.Add(SettingsControls.Glyph(VoiceIcons.PhoneAndroid, 18));
        device.Children.Add(new TextBlock { Text = ComposerHost.Session.Policy.Device, FontSize = 14,
            FontWeight = FontWeight.Medium, LineHeight = 20 });
        var status = new TextBlock { Name = "PeerDelivery", FontSize = 14, LineHeight = 20,
            FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
        var spinner = new MaterialCircularProgress(14, 2, surface.ReducedMotion) { Margin = new Thickness(0, 0, 6, 0) };
        spinner.Bind(MaterialCircularProgress.ForegroundProperty, ComposerHost.GetResourceObservable("Primary"));
        var check = SettingsControls.Glyph(RoundedIcons.Check, 16);
        check.Bind(MaterialIcon.ForegroundProperty, ComposerHost.GetResourceObservable("Primary"));
        check.Margin = new Thickness(0, 0, 4, 0);
        var delivery = new DockPanel { Children = { check, spinner, status } };
        var header = new WrapPanel { Children = { device, delivery } };
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
        description.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, ComposerHost.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(PeerCard(new StackPanel { Spacing = 6, Children = { header, description } }));
        var retry = MaterialControls.DialogAction(Get("Retry"), "RetryPeerChat");
        var done = MaterialControls.DialogAction(Get("Close"), "ClosePeerDetails");
        done.Click += (_, _) => dialog.Dismiss();
        retry.Click += (_, _) =>
        {
            if (currentDialog() == dialog && !Peers.Actions.Closing && service == Peers.Service &&
                service.ChatChoice(id).Root == item.Root) service.Retry(id);
        };
        AddPeerActions(dialog, item);
        dialog.Footer.Children.Add(retry);
        dialog.Footer.Children.Add(done);
        dialog.Section.Children.Add(dialog.Footer);
        void Refresh()
        {
            var state = service.Details(id);
            if (state == null || service != Peers.Service || service.ChatChoice(id).Root != item.Root || ComposerHost.Session.Policy.Pair != pair)
            {
                dialog.Dismiss();
                return;
            }
            retry.IsVisible = service.Enabled && state.CanRetry;
            check.IsVisible = state.Status == "Synced";
            spinner.IsVisible = state.Status is "Syncing" or "Transferring attachments";
            string label = PeerStateLabel(state);
            status.Text = Get(label);
            TintPeerLabel(status, label, highlightSuccess: true);
            var lines = new List<string>();
            if (state.LastSynced is { } time)
                lines.Add(Get("Last confirmed: %1$s").Replace("%1$s", time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
            if (state.Files is > 0 && state.Bytes is long bytes)
                lines.Add(Get("Attachments") + $" · {state.Files} · {StorageSettings.StorageBytes(bytes)}");
            if (label == "Sync blocked")
                lines.Add(Get("Could not update sharing. Check that the chat has finished and all files are available."));
            description.Text = string.Join("\n", lines);
            description.IsVisible = lines.Count > 0;
        }
        void Changed() => Dispatcher.UIThread.Post(() => { if (currentDialog() == dialog) Refresh(); });
        service.Changed += Changed;
        try
        {
            Refresh();
            if (Enum.TryParse<PeerAction>(await ShowPeerDialogAsync(dialog, done), out var action))
                await ManagePeerChatAsync(service, pair, item, action);
        }
        finally { service.Changed -= Changed; }
    }
}
