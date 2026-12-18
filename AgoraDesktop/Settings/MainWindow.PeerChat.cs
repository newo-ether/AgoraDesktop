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

    private IEnumerable<WebMenuItem> SyncMenuEntries(StoredConversation? chat, bool enabled)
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
                        _composerDraft = _runtime.Store.ChooseNewChatSync(_draftOwner, sharing ? "" : policy.DraftKey!);
                    }
                    catch (SyncScopeChangedException) { Notice(Get(ReviewNewChat)); }
                    catch (Exception) { Notice(Get("Storage unavailable")); }
                }, enabled && (sharing || policy.Enabled), ReadChecked: () => sharing && policy.Allows(choice),
                SupportingText: _ => !policy.Allows(choice) ? Get("Sync blocked")
                    : policy.Enabled ? policy.Device! : Get("Paused"));
            yield break;
        }
        if (policy.Pair == null || _peer is not { } peer || SqliteConversationStore.AgentParent(chat) != null) yield break;
        bool shared = peer.ChatStatus(chat.Id).Length > 0;
        yield return new("ConversationSync", Get(shared ? "Stop Syncing" : "Sync Chat"), SettingsSymbols.SyncDesktop,
            async () =>
            {
                if (_peer != peer || _runtime.Store.NewChatSync.Pair != policy.Pair ||
                    (peer.ChatStatus(chat.Id).Length > 0) != shared) return;
                try
                {
                    if (shared) await peer.UnshareAsync(chat.Id);
                    else await peer.ShareAsync(chat.Id);
                    UpdateDrawerSyncLabels();
                }
                catch (Exception) { Notice(Get("Could not update sharing. Check that the chat has finished and all files are available.")); }
            }, enabled);
        if (shared)
            yield return new("ConversationSyncDetails", Get("Sync Details"), RoundedIcons.Info,
                async () => await ShowPeerDetailsAsync(peer, chat.Id, chat.Title));
    }

    private async Task ShowPeerDetailsAsync(PeerSyncService service, string id, string title)
    {
        if (_pageDialog != null || service != _peer || _runtime.Store.NewChatSync.Pair is not { } pair) return;
        SyncItem item;
        try { item = (await service.ManagedChatsAsync(pair)).Single(x => x.Id == id); }
        catch (Exception) { Notice(Get("Storage unavailable")); return; }
        if (_pageDialog != null || service != _peer || item.Deleted > 0 || item.Evicted) return;
        var dialog = new WebPageDialog(Get("Sync Details"), ReducedMotion, scaleFromCenter: true);
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 22 };
        description.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var retry = MaterialControls.DialogAction(Get("Retry"), "RetryPeerChat");
        var done = MaterialControls.DialogAction(Get("Close"), "ClosePeerDetails");
        done.Click += (_, _) => dialog.Dismiss();
        retry.Click += (_, _) => service.Retry(id);
        dialog.Section.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8) });
        dialog.Section.Children.Add(description);
        AddPeerActions(dialog, item);
        dialog.Footer.Children.Add(retry);
        dialog.Footer.Children.Add(done);
        dialog.Section.Children.Add(dialog.Footer);
        void Refresh()
        {
            var state = service.Details(id);
            retry.IsVisible = state != null && service.Enabled && state.Status is not ("Paused" or "Synced" or "Syncing" or "Transferring attachments");
            if (state == null) { description.Text = Get("On this device"); return; }
            var lines = new List<string>
            {
                _runtime.Store.NewChatSync.Device ?? "",
                PeerSubtitle(service, id, PeerScope.Full)
            };
            if (state.LastSynced is { } time)
                lines.Add(Get("Last confirmed: %1$s").Replace("%1$s", time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
            if (state.Files is > 0 && state.Bytes is long bytes)
                lines.Add(Get("Attachments") + $" · {state.Files} · {bytes / 1048576d:0.##} MiB");
            string? issue = state.Failure switch
            {
                "busy" => "Waiting for generation to finish",
                "media" => "Attachment unavailable",
                "limit" => "Chat exceeds sync limits",
                "unsupported" => "Unsupported chat history",
                _ when state.Status == "Sync blocked" => "Could not update sharing. Check that the chat has finished and all files are available.",
                _ when state.Status == "Waiting for phone" => "Waiting for phone",
                _ => null
            };
            if (issue != null && Get(issue) != Get(state.Status)) lines.Add(Get(issue));
            description.Text = string.Join("\n", lines);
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
