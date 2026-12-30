using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

internal enum SelectionKind { Run, Message }

// One connection is serialized here; independent stores contend through SQLite transactions.
public sealed partial class SqliteConversationStore : IDisposable
{
    public ConversationRecovery Recovery { get; }
    private readonly SqliteConnection connection;
    private readonly object gate = new();

    public SqliteConversationStore(string databasePath) : this(databasePath, TimeProvider.System) { }

    public SqliteConversationStore(string databasePath, TimeProvider clock)
    {
        syncClock = clock ?? throw new ArgumentNullException(nameof(clock));
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Database path must be absolute.", nameof(databasePath));
        connection = ConversationSchema.Open(databasePath);
        Recovery = new(gate, connection, PublishConversationChange);
    }

    public IReadOnlyList<ConversationFootprint> ReadFootprints() => ReadFootprints(out _, CancellationToken.None);

    public IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token) =>
        new ConversationFootprintReader(connection.DataSource, MediaDirectory).Read(out mediaBytes, token);

    public IReadOnlyList<HistoryHit> SearchHistory(string query, int limit, HistoryFilter filter,
        Func<string, bool> citationMatches, CancellationToken token) =>
        new ConversationHistoryReader(connection.DataSource).SearchHistory(query, limit, filter, citationMatches, token);

    public HistoryBranch? ReadSelectedHistory(string conversation, string? owner, CancellationToken token,
        Func<IReadOnlyList<string>, IEnumerable<string>> page) =>
        new ConversationHistoryReader(connection.DataSource).ReadSelectedHistory(conversation, owner, token, page);

    public IEnumerable<SelectedTextRow> ReadSelectedText(string? conversation, CancellationToken token) =>
        new SelectedTextReader(connection.DataSource).ReadSelectedText(conversation, token);

    public DurableGraphSnapshot? ReadSnapshot(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            var conversation = ReadConversation(transaction, conversationId);
            if (conversation is null) return null;
            var runs = ReadRuns(transaction, conversationId);
            var messages = ReadMessages(transaction, conversationId);
            var snapshot = new DurableGraphSnapshot(conversation, runs, messages,
                ReadSelections(transaction, SelectionKind.Message, conversationId), ReadSelections(transaction, SelectionKind.Run, conversationId));
            transaction.Commit();
            return snapshot;
        }
    }

    private StoredConversation? ReadConversation(SqliteTransaction transaction, string id, bool includeHidden = false)
    {
        using var command = Command(transaction, """
            SELECT id,title,model_id,last_updated,data_changed_at,unread,payload FROM conversations
            WHERE id=$id AND ($all OR id NOT IN sync_hidden)
            """, ("$id", id), ("$all", includeHidden));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))) : null;
    }

    private List<StoredRun> ReadRuns(SqliteTransaction transaction, string conversationId)
    {
        using var command = Command(transaction, "SELECT id,conversation_id,parent_run_id,status,current_pass,started_at,checkpoint_at,stop_at,ended_at,end_reason,payload FROM runs WHERE conversation_id=$c ORDER BY started_at,id", ("$c", conversationId));
        using var reader = command.ExecuteReader();
        var result = new List<StoredRun>();
        while (reader.Read()) result.Add(ReadRunRow(reader));
        return result;
    }

    private static StoredRun ReadRunRow(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), Text(reader, 2),
        (RunStatus)reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetInt64(6),
        Number(reader, 7), Number(reader, 8), reader.IsDBNull(9) ? null : (RunEndReason)reader.GetInt32(9), new JsonObjectPayload(reader.GetString(10)));

    private const string MessageSelect = "SELECT id,conversation_id,parent_id,run_id,run_sequence,role,status,timestamp,model_name,consumed_at_pass,payload FROM messages WHERE conversation_id=$c";

    private List<StoredMessage> ReadRunMessages(SqliteTransaction transaction, StoredRun run)
    {
        using var command = Command(transaction, MessageSelect + " AND run_id=$run ORDER BY run_sequence",
            ("$c", run.ConversationId), ("$run", run.Id));
        return ReadMessageRows(command);
    }

    private List<StoredMessage> ReadMessages(SqliteTransaction transaction, string conversationId,
        string? runIds = null)
    {
        const string order = " ORDER BY run_id,run_sequence";
        using var command = runIds == null ? Command(transaction, MessageSelect + order, ("$c", conversationId)) :
            Command(transaction, MessageSelect + " AND run_id IN (SELECT value FROM json_each($runs))" + order,
                ("$c", conversationId), ("$runs", runIds));
        return ReadMessageRows(command);
    }

    private static List<StoredMessage> ReadMessageRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var result = new List<StoredMessage>();
        while (reader.Read()) result.Add(ReadMessageRow(reader));
        return result;
    }

    private static StoredMessage ReadMessageRow(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), Text(reader, 2),
        reader.GetString(3), reader.GetInt64(4), (StoredMessageRole)reader.GetInt32(5), (StoredMessageStatus)reader.GetInt32(6),
        reader.GetInt64(7), Text(reader, 8), reader.IsDBNull(9) ? null : reader.GetInt32(9), new JsonObjectPayload(reader.GetString(10)));

    private static string SelectionTable(SelectionKind kind) => kind switch
    {
        SelectionKind.Run => "run_selections",
        SelectionKind.Message => "message_selections",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private List<BranchSelection> ReadSelections(SqliteTransaction transaction, SelectionKind kind, string conversationId)
    {
        using var command = Command(transaction, $"SELECT parent_id,child_id FROM {SelectionTable(kind)} WHERE conversation_id=$c ORDER BY parent_id", ("$c", conversationId));
        using var reader = command.ExecuteReader();
        var result = new List<BranchSelection>();
        while (reader.Read()) result.Add(new BranchSelection(Text(reader, 0), reader.GetString(1)));
        return result;
    }

    private SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private int Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }
    private long ScalarLong(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long? Number(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
    public void Dispose()
    {
        lock (gate) connection.Dispose();
    }
}
