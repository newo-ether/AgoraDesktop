using System.Text.Json;
using Agora.Execution.Sync;
using Agora.Storage;
using static Agora.Execution.WebBrowserJson;

namespace Agora.Execution;

// Per socket. The session actor serializes navigation and commands; a disconnect
// also cancels the token while a grant change is waiting for the peer lock.
internal sealed class WebChatSync(SqliteConversationStore store, Func<StoredConversation, bool> isChat,
    Func<PeerSyncService?> currentPeer)
{
    internal WebChatSync(DesktopRuntime runtime) : this(runtime.Store, runtime.IsChat,
        () => runtime.RemoteServices.IsClosing ? null : runtime.BrowserSync) { }

    private sealed record Target(PeerSyncService Peer, NewChatPolicy Policy, StoredConversation Chat, PeerChatChoice Choice)
    {
        internal bool Shared => Choice.Root != null;
        internal bool Paused => !Policy.Enabled || Shared && !Choice.Enabled;
    }

    private sealed record Offer(string RequestId, WebBrowserView View, Target Target);
    private Offer? offer;

    private Target? Inspect(string id)
    {
        var policy = store.NewChatSync;
        if (policy.Pair is not { } pair || string.IsNullOrWhiteSpace(policy.Device) ||
            currentPeer() is not { Paired: true } peer ||
            store.ReadChatHeader(id) is not { } chat || !isChat(chat)) return null;
        // Native Desktop roots may predate the explicit "user" origin field.
        var metadata = chat.Payload.Element;
        if (metadata.TryGetProperty("origin", out var origin) &&
                (origin.ValueKind != JsonValueKind.String || origin.GetString() != "user") ||
            metadata.TryGetProperty("parentConversationId", out var parent) && parent.ValueKind != JsonValueKind.Null ||
            metadata.TryGetProperty("taskId", out var task) && task.ValueKind != JsonValueKind.Null) return null;
        var choice = peer.ChatChoice(id);
        var root = store.ActiveSyncRoot(pair, id);
        if (root == null && store.HasSyncBinding(id)) return null;
        if (choice.Root != root || !ReferenceEquals(store.NewChatSync, policy) || currentPeer() != peer)
            throw new SyncScopeChangedException();
        return new(peer, policy, chat, choice);
    }

    private void RequireCurrent(Target target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(store.NewChatSync, target.Policy) || Inspect(target.Chat.Id) != target)
            throw new SyncScopeChangedException();
        token.ThrowIfCancellationRequested();
    }

    private async Task<Target> ChangeAsync(Target target, string? action, CancellationToken token)
    {
        void Authorize() => RequireCurrent(target, token);
        switch (action)
        {
            case "start" when target.Policy.Enabled && !target.Choice.Enabled:
            case "stop" when target.Shared:
                // Stop revokes the grant even when its transfer was paused.
                await target.Peer.ChangeChatAsync(target.Policy.Pair!, target.Choice, action == "start", Authorize)
                    .ConfigureAwait(false);
                break;
            case "retry" when target.Shared && !target.Paused:
                if (!target.Peer.Retry(target.Choice, Authorize)) throw new SyncScopeChangedException();
                break;
            default:
                throw new SyncScopeChangedException();
        }

        token.ThrowIfCancellationRequested();
        var after = Inspect(target.Chat.Id);
        if (after == null || after.Peer != target.Peer || !ReferenceEquals(after.Policy, target.Policy) ||
            action == "start" && (!after.Shared || after.Paused) ||
            action == "stop" && after.Shared || action == "retry" && after.Choice != target.Choice)
            throw new SyncScopeChangedException();
        return after;
    }

    private static string Status(Target target, PeerChatDetails? details) =>
        target.Paused ? "paused" : details?.Status switch
        {
            "Synced" => "synced",
            "Syncing" or "Transferring attachments" => "syncing",
            "Sync blocked" or "Update both devices to sync" => "blocked",
            "Waiting for phone" or "Connection failed" or "Connecting" => "offline",
            _ => "pending"
        };

    internal async Task<object?> ExecuteAsync(WebBrowserView view, JsonElement command)
    {
        view.Token.ThrowIfCancellationRequested();
        var id = Text(command, "conversationId");
        long actionId = Number(command, "actionId");
        if (view.Sequence < 0 || Value(command, "seq") is not { ValueKind: JsonValueKind.Number } seq ||
            !seq.TryGetInt64(out long sequence) || sequence != view.Sequence ||
            Text(command, "connectionId") != view.Id || actionId <= 0 || string.IsNullOrWhiteSpace(id)) return null;

        var previous = Interlocked.Exchange(ref offer, null);
        bool success = false;
        Target? target = null;
        PeerChatDetails? details = null;
        string requestId = "";
        try
        {
            var action = Text(command, "value");
            if (action == "inspect") target = Inspect(id);
            else
            {
                if (previous == null || Text(command, "requestId") != previous.RequestId ||
                    previous.View.Id != view.Id || previous.View.Sequence != view.Sequence ||
                    previous.View.ConversationId != view.ConversationId || previous.View.Target != view.Target ||
                    previous.Target.Chat.Id != id || previous.View.Token.IsCancellationRequested)
                    throw new SyncScopeChangedException();
                target = await ChangeAsync(previous.Target, action, view.Token).ConfigureAwait(false);
            }

            view.Token.ThrowIfCancellationRequested();
            if (target != null)
            {
                details = target.Peer.Details(id);
                if (details?.Choice != (target.Shared ? target.Choice : null))
                    throw new SyncScopeChangedException();
                requestId = Guid.NewGuid().ToString("N");
                offer = new(requestId, view, target);
            }
            success = true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Do not serialize storage errors, peer identities or filesystem paths.
            target = null;
            details = null;
        }

        view.Token.ThrowIfCancellationRequested();
        return new
        {
            type = "conversation_sync", connectionId = view.Id, seq = view.Sequence, actionId, conversationId = id,
            success, available = target != null, shared = target?.Shared == true,
            device = target?.Policy.Device ?? "", requestId,
            status = target is { Shared: true } ? Status(target, details) : null, paused = target?.Paused == true,
            canRetry = target is { Shared: true, Paused: false } && details?.CanRetry == true,
            lastConfirmed = details?.LastSynced?.ToUnixTimeMilliseconds()
        };
    }
}
