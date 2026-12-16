namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    internal string? ReadAutomationState()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            return command.ExecuteScalar() as string;
        }
    }

    internal string InitializeAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            Execute(transaction, "INSERT OR IGNORE INTO automation_state(id,payload) VALUES(1,$p)", ("$p", payload));
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            var saved = (string)command.ExecuteScalar()!;
            transaction.Commit();
            return saved;
        }
    }

    internal void WriteAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            WriteAutomationState(transaction, payload);
            transaction.Commit();
        }
    }

    private void WriteAutomationState(Microsoft.Data.Sqlite.SqliteTransaction transaction, string payload) =>
        Execute(transaction, "INSERT INTO automation_state(id,payload) VALUES(1,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", ("$p", payload));
}
