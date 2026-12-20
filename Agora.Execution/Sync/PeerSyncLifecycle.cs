using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public enum PeerAction { Pause, Resume, Remove, Reopen, Copy, Trash, Restore, Purge, Recover, Alternate, Keep }

public sealed partial class PeerSyncService
{
    private PeerLifeDelivery delivery = new();
    private HashSet<string> lifePending = new();

    public bool LifecyclePending(string root)
    {
        lock (gate) return lifePending.Contains(root);
    }

    public Task<IReadOnlyList<SyncItem>> ManagedChatsAsync(string pair) => Task.Run(() =>
    {
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            return store.ListSyncItems(pair);
        }
    });

    public Task EmptyTrashAsync(string pair, IReadOnlyList<SyncItem> items) => Task.Run(() =>
    {
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            store.EmptySyncTrash(pair, items);
            foreach (var item in items)
            {
                delivery.Invalidate(item.Root);
                lifePending.Add(item.Root);
            }
            if (Status == "Synced") Status = "Some chats pending";
        }
        HistoryChanged?.Invoke();
        NotifyChanged();
    });

    public Task<string?> ManageAsync(string pair, SyncItem expected, PeerAction action) => Task.Run(() =>
    {
        string? created = null;
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            var item = store.ListSyncItems(pair).Single(x => x.Root == expected.Root && x.Id == expected.Id);
            Check(item == expected && item.Id.Length != 0);
            string id = item.Id;
            switch (action)
            {
                case PeerAction.Pause:
                case PeerAction.Resume:
                    store.SetSyncPaused(pair, id, action == PeerAction.Pause);
                    break;
                case PeerAction.Remove:
                    if (!chatStates.TryGetValue(id, out var grant) || grant.Confirmed == 0 ||
                        grant.ExportedAt is not long stamp || !store.ReadSyncStates(pair).TryGetValue(item.Root, out var json)
                        || !delivery.Confirmed(item.Root, json)) throw new InvalidOperationException();
                    store.EvictSync(pair, id, stamp);
                    break;
                case PeerAction.Reopen: store.ReopenSync(pair, id); break;
                case PeerAction.Copy:
                case PeerAction.Recover: created = store.SaveSyncCopy(pair, id); break;
                case PeerAction.Trash: store.TrashSync(pair, id); break;
                case PeerAction.Restore: created = store.RestoreSync(pair, id); break;
                case PeerAction.Purge: store.PurgeSync(pair, id); break;
                case PeerAction.Alternate:
                case PeerAction.Keep:
                    Check(item.OtherTitle != null);
                    store.ResolveSyncTitle(pair, id, action == PeerAction.Keep ? item.Title : item.OtherTitle!);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
            if (action is not (PeerAction.Copy or PeerAction.Recover))
            {
                delivery.Invalidate(item.Root);
                lifePending.Add(item.Root);
                MarkDirty(id);
                if (Status == "Synced") Status = "Some chats pending";
            }
            RefreshGrants(pair);
        }
        HistoryChanged?.Invoke();
        NotifyChanged();
        return created;
    });

    private async Task<bool> ExchangeLifecycle(PeerProtocol protocol, string pair, PeerInventory inventory,
        CancellationToken token)
    {
        bool changed = false;
        await protocol.ReceiveLife((root, json) =>
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!store.ApplySyncState(pair, root, json)) return;
                changed = true;
                inventory.Receipts.Remove(root);
            }
        }, root =>
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                chatStates.Values.FirstOrDefault(x => x.Root == root)?.Dirty();
                delivery.Invalidate(root);
            }
        });
        IReadOnlyDictionary<string, string> states;
        PeerLifeDelivery session;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            session = delivery;
            states = store.ReadSyncStates(pair);
            lifePending = states.Where(x => !session.Confirmed(x.Key, x.Value)).Select(x => x.Key).ToHashSet();
        }
        if (changed) HistoryChanged?.Invoke();
        var reopen = store.ReopeningSyncRoots(pair);
        foreach (var root in reopen) inventory.Receipts.Remove(root);
        bool complete = await protocol.SendLife(session, states, reopen,
            root => !token.IsCancellationRequested && store.CanSendSyncState(pair, root, states[root]));
        bool acknowledged;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            acknowledged = lifePending.RemoveWhere(root => states.TryGetValue(root, out var value) &&
                session.Confirmed(root, value)) > 0;
        }
        if (acknowledged) HistoryChanged?.Invoke();
        return complete;
    }
}
