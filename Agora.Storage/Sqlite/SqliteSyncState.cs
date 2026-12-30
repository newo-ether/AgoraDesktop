using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncRootRows;

namespace Agora.Storage;

public sealed record SyncItem(string Id, string Root, string Title, bool Paused, bool Evicted,
    long Deleted, bool Purged, bool Recovery, string? OtherTitle, string? Preview = null, bool ClockHold = false);

internal sealed class SyncStateQueries(ConversationWriter session, SyncMetadataRows metadata, SyncLifecycle lifecycle)
{
    internal bool CanSyncRoot(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            return SyncRootRows.CanSyncRoot(tx, pair, root);
        }
    }

    internal void ResolveSyncTitle(string pair, string id, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var entry = OwnedSync(tx, pair, id);
            if (entry.State.Title is not { Other: not null } t || (t.Value != title && t.Other != title) ||
                !metadata.RecordLocalFields(tx, id, title, null))
                throw new InvalidOperationException("Stale sync conflict.");
            Execute(tx, "UPDATE conversations SET title=$t,data_changed_at=max(data_changed_at,$now) WHERE id=$id",
                ("$t", title), ("$id", id), ("$now", metadata.SyncNow));
            session.CommitChange(tx, id);
        }
    }

    internal bool CanSendSyncState(string pair, string root, string state)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            return ScalarLong(tx, """
                SELECT count(*) FROM sync_roots LEFT JOIN sync_states USING(root)
                WHERE pair=$p AND root=$r AND ifnull(paused,0)=0 AND ifnull(eviction,0)<>1
                AND (state IS NULL OR state=$s)
                AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0)
                """, ("$p", pair), ("$r", root), ("$s", state)) == 1;
        }
    }

    internal IReadOnlyDictionary<string, string> ReadSyncStates(string pair)
    {
        CheckSyncId(pair);
        lifecycle.ExpireSyncTrash(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, """
                SELECT root,state,title,json_extract(payload,'$.isPinned') FROM sync_roots
                LEFT JOIN sync_states USING(root) LEFT JOIN conversations ON conversations.id=conversation_id
                WHERE pair=$pair AND ifnull(paused,0)=0 AND ifnull(eviction,0)<>1
                AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0) ORDER BY root
                """, ("$pair", pair));
            using var reader = cmd.ExecuteReader();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                string root = reader.GetString(0);
                result.Add(root, Text(reader, 1) ?? EncodeState(new(root, new(0, 0, false, reader.GetString(2)),
                    new(0, 0, !reader.IsDBNull(3) && reader.GetBoolean(3)), 0, false, [], [])));
            }
            return result;
        }
    }

    internal IReadOnlyList<SyncItem> ListSyncItems(string pair)
    {
        CheckSyncId(pair);
        lifecycle.ExpireSyncTrash(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, """
                SELECT ifnull(conversation_id,''), root, ifnull(title,''), ifnull(paused,0), ifnull(eviction,0),
                    ifnull(json_extract(state,'$.deleted'),0), ifnull(json_extract(state,'$.purged'),0), 0,
                    json_extract(state,'$.title.other'),NULL,ticks,elapsed
                FROM sync_roots LEFT JOIN sync_states USING(root) LEFT JOIN conversations ON conversations.id=conversation_id
                LEFT JOIN sync_trash_clock USING(root)
                WHERE pair=$p AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0)
                UNION ALL
                SELECT c.id,r.root,c.title,0,0,0,0,1,NULL,
                    (SELECT substr(json_extract(m.payload,'$.text'),1,200)
                     FROM messages m WHERE m.conversation_id=c.id AND length(json_extract(m.payload,'$.text'))>0
                     ORDER BY m.timestamp,m.run_sequence,m.id LIMIT 1),NULL,NULL
                FROM sync_recovery rec
                JOIN conversations c ON c.id=rec.conversation_id JOIN sync_roots r USING(root)
                WHERE r.pair=$p
                """, ("$p", pair));
            using var r = cmd.ExecuteReader();
            var result = new List<SyncItem>();
            while (r.Read())
                result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt32(4) == 1,
                    r.GetInt64(5), r.GetBoolean(6), r.GetBoolean(7), Text(r, 8), Text(r, 9),
                    !r.IsDBNull(10) && metadata.ClockHold(r.GetInt64(5), r.GetInt64(10), r.GetInt64(11))));
            return result;
        }
    }

    internal string? ActiveSyncRoot(string pair, string id)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, "SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id=$id AND conversation_id NOT IN sync_hidden",
                ("$pair", pair), ("$id", id));
            return cmd.ExecuteScalar() as string;
        }
    }
}
