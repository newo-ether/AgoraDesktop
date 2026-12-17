using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public sealed record PeerChatDetails(string Status, string? Failure, DateTimeOffset? LastSynced,
    int? Files, long? Bytes);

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

    public Task SetSyncNewChatsAsync(bool enabled)
    {
        var recipient = profile?.Roster ?? throw new InvalidOperationException();
        return Task.Run(() =>
        {
            lock (gate)
            {
                Check(!disposed && profile?.Roster == recipient);
                Save(profile! with { SyncNewChats = enabled });
            }
            NotifyChanged();
        });
    }

    public PeerChatDetails? Details(string id)
    {
        lock (gate)
        {
            if (!chatStates.TryGetValue(id, out var grant)) return null;
            return new(ChatStatus(id), grant.Failure, grant.LastSynced, grant.Files, grant.Bytes);
        }
    }

    // Desktop is the listener. Retry invalidates this receipt for the next authenticated exchange.
    public void Retry(string id)
    {
        lock (gate)
        {
            if (disposed || !Enabled || !chatStates.TryGetValue(id, out var grant)) return;
            grant.Dirty();
            if (Status == "Synced") Status = "Some chats pending";
        }
        NotifyChanged();
    }
}
