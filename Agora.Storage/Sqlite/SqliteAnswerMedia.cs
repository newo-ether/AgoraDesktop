namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public sealed record AnswerBinding(string Root, string Wire, string Local, string Conversation, bool Imported);

    public StoredMessage? ReadAnswer(AnswerBinding owner)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return ReadMessage(tx, owner.Conversation, owner.Local);
        }
    }

    // Resolve the exact active message, never a peer-supplied path or an entire history snapshot.
    public AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            const string query = """
                SELECT n.root,n.portable,n.local_id,m.conversation_id,m.run_id GLOB 'peer_*'
                FROM sync_nodes n JOIN messages m ON m.id=n.local_id
                JOIN sync_roots r ON r.root=n.root JOIN sync_full f ON f.root=r.root
                JOIN sync_states s ON s.root=r.root
                WHERE r.pair=$pair AND r.conversation_id IS NOT NULL AND s.paused=0 AND s.eviction=0
                AND s.empty=0 AND m.role=1 AND n.kind=1 AND
                """;
            using var cmd = root == null
                ? Command(tx, query + " n.local_id=$id AND n.root IN (SELECT root FROM sync_roots WHERE pair=$pair)",
                    ("$pair", pair), ("$id", message))
                : Command(tx, query + " n.portable=$id AND n.root=$r", ("$pair", pair), ("$id", message), ("$r", root));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var result = new AnswerBinding(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(4));
            reader.Close();
            return CanSyncRoot(tx, pair, result.Root) ? result : null;
        }
    }
}
