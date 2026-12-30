using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// One gate and one connection per opened profile. Publish only after a successful commit.
internal sealed class ConversationWriter(SqliteConnection connection)
{
    internal object Gate { get; } = new();
    internal SqliteConnection Connection { get; } = connection;

    // Consumers re-read durable state. A notification never carries an authoritative row snapshot.
    internal event Action<string>? Changed;

    internal void CommitChange(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        transaction.Commit();
        PublishConversationChange(conversationId);
    }

    internal void PublishConversationChange(string conversationId)
    {
        var observers = Changed;
        if (observers is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (Action<string> observer in observers.GetInvocationList())
            {
                try { observer(conversationId); }
                catch (Exception error)
                {
                    // Do not include private payloads or prevent the next observer from rereading.
                    System.Diagnostics.Trace.TraceWarning("Conversation observer failed: {0}", error.GetType().Name);
                }
            }
        });
    }
}
