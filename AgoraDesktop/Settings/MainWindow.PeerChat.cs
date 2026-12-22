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
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string ReviewNewChat = "Review sync";

    private IEnumerable<WebMenuItem> SyncMenuEntries(StoredConversation? chat, bool enabled, bool drawer = false)
    {
        var policy = _runtime.Store.NewChatSync;
        if (chat == null)
        {
            if (_draftOwner != "new-chat") yield break;
            string choice = policy.Choice(_composerDraft);
            if (policy.Pair == null && choice.Length == 0) yield break;
            bool sharing = choice.Length != 0;
            yield return new("NewChatSync", Get(policy.Allows(choice) ? "Sync Chat" : "On this device"), SettingsSymbols.SyncDesktop,
                () =>
                {
                    if (_draftOwner != "new-chat" || ComposerLocked) return;
                    try
                    {
                        // Read the draft live: a kept-open menu can be clicked
                        // again, and the snapshot above would replay the first choice.
                        _composerDraft = _runtime.Store.ChooseNewChatSync(_draftOwner,
                            policy.Choice(_composerDraft).Length != 0 ? "" : policy.DraftKey!);
                    }
                    catch (SyncScopeChangedException) { Notice(Get(ReviewNewChat)); }
                    catch (Exception) { Notice(Get("Storage unavailable")); }
                }, enabled && (sharing || policy.Enabled),
                ReadChecked: () => _draftOwner == "new-chat" &&
                    policy.Choice(_composerDraft).Length != 0 && policy.Allows(policy.Choice(_composerDraft)),
                KeepOpen: true,
                SupportingText: _ => !policy.Allows(policy.Choice(_composerDraft)) ? Get("Sync blocked")
                    : policy.Enabled ? policy.Device! : Get("Paused"));
            yield break;
        }
        if (policy.Pair == null || _peer is not { } peer || SqliteConversationStore.AgentParent(chat) != null || _runtime.TaskSource(chat) != null) yield break;
        bool shared = peer.ChatStatus(chat.Id).Length > 0;
        bool Checked() => peer.Details(chat.Id)?.ChatEnabled == true;
        bool busy = false;
        async Task ChangeAsync()
        {
            if (busy || _peer != peer || _runtime.Store.NewChatSync.Pair != policy.Pair) return;
            busy = true;
            try
            {
                if (drawer)
                {
                    if ((peer.Details(chat.Id) != null) != shared) return;
                    if (shared) await peer.UnshareAsync(chat.Id);
                    else await peer.ShareAsync(chat.Id);
                }
                else await peer.SetChatSyncAsync(policy.Pair, chat.Id, !Checked());
                UpdateDrawerSyncLabels();
            }
            catch (Exception) { Notice(Get("Could not update sharing. Check that the chat has finished and all files are available.")); }
            finally { busy = false; }
        }
        yield return new("ConversationSync", Get(drawer && shared ? "Stop Sync" : "Sync Chat"),
            drawer && shared ? "M2.8 1.4 1.4 2.8 5 6.4A8 8 0 0 0 4 12H1l4 4 4-4H6q0-2 .5-4L16 17.5Q14 19 12 18v2q3 0 5.5-1.1l3.7 3.7 1.4-1.4zM12 4v2a6 6 0 0 1 6 6h-3l4 4 4-4h-3a8 8 0 0 0-8-8Z" : SettingsSymbols.SyncDesktop,
            () => _ = ChangeAsync(), enabled, ReadChecked: drawer ? null : Checked,
            SupportingText: drawer ? null : _ => policy.Device!,
            KeepOpen: !drawer, ExecuteAsync: drawer ? null : ChangeAsync);
        if (drawer && shared)
            yield return new("ConversationSyncDetails", Get("Sync Details"), RoundedIcons.Info,
                async () => await ShowPeerDetailsAsync(peer, chat.Id));
    }

    private MaterialBottomSheet PeerSheet(string title)
    {
        var sheet = new MaterialBottomSheet("Sync Details", ReducedMotion);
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

    private async Task ShowPeerDetailsAsync(PeerSyncService service, string id)
    {
        if (_pageDialog != null || service != _peer || _runtime.Store.NewChatSync.Pair is not { } pair) return;
        SyncItem item;
        try { item = (await service.ManagedChatsAsync(pair)).Single(x => x.Id == id); }
        catch (Exception) { Notice(Get("Storage unavailable")); return; }
        if (_pageDialog != null || service != _peer || item.Deleted > 0 || item.Evicted ||
            _runtime.Store.NewChatSync.Pair != pair || service.Details(id) == null) return;
        var dialog = PeerSheet(PeerTitle(item));
        var device = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
            Margin = new Thickness(0, 0, 16, 0) };
        device.Children.Add(SettingsControls.Glyph(VoiceIcons.PhoneAndroid, 18));
        device.Children.Add(new TextBlock { Text = _runtime.Store.NewChatSync.Device, FontSize = 14,
            FontWeight = FontWeight.Medium, LineHeight = 20 });
        var status = new TextBlock { Name = "PeerDelivery", FontSize = 14, LineHeight = 20,
            FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
        var spinner = new WebCircularProgress(14, 2, ReducedMotion) { Margin = new Thickness(0, 0, 6, 0) };
        spinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        var check = SettingsControls.Glyph(RoundedIcons.Check, 16);
        check.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("Primary"));
        check.Margin = new Thickness(0, 0, 4, 0);
        var delivery = new DockPanel { Children = { check, spinner, status } };
        var header = new WrapPanel { Children = { device, delivery } };
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
        description.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(PeerCard(new StackPanel { Spacing = 6, Children = { header, description } }));
        var retry = MaterialControls.DialogAction(Get("Retry"), "RetryPeerChat");
        var done = MaterialControls.DialogAction(Get("Close"), "ClosePeerDetails");
        done.Click += (_, _) => dialog.Dismiss();
        retry.Click += (_, _) => service.Retry(id);
        AddPeerActions(dialog, item);
        dialog.Footer.Children.Add(retry);
        dialog.Footer.Children.Add(done);
        dialog.Section.Children.Add(dialog.Footer);
        void Refresh()
        {
            var state = service.Details(id);
            if (state == null || service != _peer || _runtime.Store.NewChatSync.Pair != pair)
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
                lines.Add(Get("Attachments") + $" · {state.Files} · {StorageBytes(bytes)}");
            if (label == "Sync blocked")
                lines.Add(Get("Could not update sharing. Check that the chat has finished and all files are available."));
            description.Text = string.Join("\n", lines);
            description.IsVisible = lines.Count > 0;
        }
        void Changed() => Dispatcher.UIThread.Post(() => { if (_pageDialog == dialog) Refresh(); });
        service.Changed += Changed;
        try
        {
            Refresh();
            if (Enum.TryParse<PeerAction>(await OpenPageDialogAsync(dialog, done), out var action))
                await ManagePeerChatAsync(service, pair, item, action);
        }
        finally { service.Changed -= Changed; }
    }
}
