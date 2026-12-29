using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public readonly record struct PeerChatChoice(string Id, string? Root, bool Enabled, long Revision);

public sealed record PeerChatDetails(string Status, string? Failure, DateTimeOffset? LastSynced,
    int? Files, long? Bytes)
{
    internal PeerChatChoice Choice { get; init; }
    public bool CanRetry => Status == "Sync blocked" && Failure != "busy";
    public bool DevicePaused { get; init; }
    public bool ChatEnabled => Status != "Paused" || DevicePaused;
}

public sealed partial class PeerSyncService
{
    public bool SyncNewChats => profile?.SyncNewChats == true;

    private void InstallNewChatPolicy()
    {
        var current = !disposed && profile?.Roster != null ? profile : null;
        store.ConfigureNewChatSync(current == null ? new NewChatPolicy(null, null, false, false)
            : new NewChatPolicy(Hex(Hash(current.Roster!)), "Android · " + PhoneTag,
                current.Enabled, current.SyncNewChats, current.DraftGeneration));
    }

    public Task SetSyncNewChatsAsync(bool enabled) => SetSyncNewChatsAsync(enabled, null);

    public Task SetSyncNewChatsAsync(bool enabled, NewChatPolicy? displayed)
    {
        var recipient = profile?.Roster ?? throw new InvalidOperationException();
        return Task.Run(() =>
        {
            lock (gate)
            {
                Check(!disposed && profile?.Roster == recipient);
                if (displayed != null && !ReferenceEquals(displayed, store.NewChatSync))
                    throw new SyncScopeChangedException();
                Save(profile! with { SyncNewChats = enabled });
            }
            NotifyChanged();
        });
    }

    public PeerChatDetails? Details(string id) => grants.Details(id);

    public PeerChatChoice ChatChoice(string id) =>
        grants.DisplayedChoice(id);

    // Desktop is the listener. Retry invalidates this receipt for the next authenticated exchange.
    public void Retry(string id)
    {
        lock (gate)
        {
            if (disposed || !Enabled || !grants.Active.TryGetValue(id, out var grant) || grant.Paused ||
                grant.State != "Sync blocked" || grant.Failure == "busy" || Details(id)?.CanRetry != true) return;
            grant.Dirty();
            if (Status == "Synced") Status = "Some chats pending";
        }
        NotifyChanged();
    }
}
