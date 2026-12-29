using System.Text.Json;
using Agora.Execution.Sync;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private volatile PeerSyncService? browserSync;
    internal event Action? BrowserSyncChanged;

    // The native window restores the pairing asynchronously, possibly after the browser connects.
    public PeerSyncService? BrowserSync
    {
        get => browserSync;
        set
        {
            if (ReferenceEquals(browserSync, value)) return;
            if (browserSync is { } old) old.Changed -= ReportBrowserSync;
            browserSync = value;
            if (value != null) value.Changed += ReportBrowserSync;
            ReportBrowserSync();
        }
    }

    private void ReportBrowserSync() => BrowserSyncChanged?.Invoke();
}

internal sealed partial class WebBrowserSession
{
    private sealed record DeleteTarget(long Seq, string? Open, StoredConversation Chat, string? Message,
        string? Pair = null, SyncItem? Item = null, string? Device = null);

    private sealed record DeleteOffer(string Token, DeleteTarget Target, BranchRemovalConfirmation? Branch);
    private DeleteOffer? deleteOffer;

    private async Task<DeleteTarget> ResolveDeleteAsync(string id, string? message)
    {
        if (message != null && (conversationId != id || string.IsNullOrWhiteSpace(message)))
            throw new InvalidOperationException();
        var chat = runtime.Store.ReadChatHeader(id) ?? throw new InvalidOperationException();
        var target = new DeleteTarget(seq, conversationId, chat, message);
        if (!runtime.Store.HasSyncBinding(id)) return target;
        var policy = runtime.Store.NewChatSync;
        if (policy.Pair is not { } pair || string.IsNullOrWhiteSpace(policy.Device) ||
            runtime.BrowserSync is not { } service) throw new InvalidOperationException();
        var item = (await service.ManagedChatsAsync(pair)).Single(row =>
            row.Id == id && !row.Evicted && !row.Purged && !row.Recovery && row.Deleted == 0);
        return target with { Pair = pair, Item = item, Device = "Desktop · " + policy.Device };
    }

    private async Task<BranchRemovalConfirmation?> AuthorizeBranchDeleteAsync(JsonElement command, string message)
    {
        var offered = deleteOffer;
        deleteOffer = null;
        if (offered?.Branch == null || Text(command, "connectionId") != Id || Text(command, "conversationId") != conversationId ||
            Text(command, "requestId") != offered.Token || offered.Target.Message != message ||
            offered.Target != await ResolveDeleteAsync(Target, message)) return null;
        return offered.Branch;
    }

    private async Task ConversationDeleteAsync(JsonElement command)
    {
        var id = Text(command, "conversationId");
        var action = Number(command, "actionId");
        if (string.IsNullOrWhiteSpace(id) || action <= 0) return;
        bool preview = Text(command, "type") == "conversation_delete_preview";
        var offered = deleteOffer;
        deleteOffer = null;
        bool success = false;
        try
        {
            if (seq < 0 || Text(command, "connectionId") != Id || Number(command, "seq") != seq)
                throw new InvalidOperationException();
            if (!preview && (offered == null || offered.Token != Text(command, "requestId") ||
                offered.Target.Chat.Id != id)) throw new InvalidOperationException();
            var target = await ResolveDeleteAsync(id, preview ? Text(command, "messageId") : null);
            if (preview)
            {
                BranchRemovalConfirmation? confirmation = null;
                if (target.Message != null)
                {
                    var graph = runtime.Store.ReadSnapshot(id);
                    if (graph == null || graph.Conversation != target.Chat ||
                        !DesktopRuntime.SelectedMessages(graph).Any(row => row.Id == target.Message))
                        throw new InvalidOperationException("The requested branch is no longer selected.");
                    confirmation = new(graph, target.Pair, target.Item?.Root);
                }
                deleteOffer = new(Guid.NewGuid().ToString("N"), target, confirmation);
            }
            else if (target == offered?.Target)
            {
                if (target.Item is { } item)
                {
                    var service = runtime.BrowserSync ?? throw new InvalidOperationException();
                    await service.ManageAsync(target.Pair!, item, PeerAction.Trash);
                }
                else await runtime.DeleteConversationTreeAsync(target.Chat);
                success = true;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Failed lookups must never downgrade a shared operation to a local delete.
            deleteOffer = null;
        }
        if (preview)
        {
            await EmitAsync(new { type = "conversation_delete_preview", connectionId = Id, conversationId = id,
                seq = Number(command, "seq"), actionId = action, requestId = deleteOffer?.Token, device = deleteOffer?.Target.Device });
            return;
        }
        await SettleAsync(command, success);
        if (success) await CatalogAsync();
    }
}
