namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public IReadOnlyList<StoredConversation> ReadConversations()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction,
                "SELECT id,title,model_id,last_updated,data_changed_at,unread,payload FROM conversations ORDER BY last_updated DESC,id");
            using var reader = command.ExecuteReader();
            var result = new List<StoredConversation>();
            while (reader.Read()) result.Add(new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))));
            reader.Close();
            transaction.Commit();
            return result.AsReadOnly();
        }
    }

    // A delayed acknowledgement must not clear a newer result or reorder the drawer.
    public bool MarkGenerationRead(StoredConversation presented)
    {
        if (!presented.HasUnreadGeneration) return false;
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            int changed = Execute(transaction,
                "UPDATE conversations SET unread=0 WHERE id=$id AND unread=1 AND data_changed_at=$seen",
                ("$id", presented.Id), ("$seen", presented.DataChangedAt));
            if (changed != 0) CommitChange(transaction, presented.Id);
            else transaction.Commit();
            return changed != 0;
        }
    }

    // Consumers re-read durable state. A notification never carries an authoritative row snapshot.
    public event Action<string>? Changed;

    private void CommitChange(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        transaction.Commit();
        var observers = Changed;
        if (observers is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (Action<string> observer in observers.GetInvocationList())
            {
                try { observer(conversationId); }
                catch (Exception) { /* A display observer cannot invalidate an already committed transaction. */ }
            }
        });
    }
}
