using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// One connection is serialized here; independent stores contend through SQLite transactions.
public sealed partial class SqliteConversationStore : IDisposable
{
    public ConversationRecovery Recovery { get; }
    private readonly SqliteConnection connection;
    private readonly object gate = new();
    private const int SchemaVersion = 10;
    private static readonly string[] Schema =
    [
        """
        CREATE TABLE conversations (
            id TEXT PRIMARY KEY NOT NULL CHECK(length(trim(id))>0), title TEXT NOT NULL, model_id TEXT,
            last_updated INTEGER NOT NULL, data_changed_at INTEGER NOT NULL, unread INTEGER NOT NULL CHECK(unread IN (0,1)),
            payload TEXT NOT NULL CHECK(json_valid(payload) AND json_type(payload)='object'))
        """,
        """
        CREATE TABLE runs (
            id TEXT PRIMARY KEY NOT NULL CHECK(length(trim(id))>0), conversation_id TEXT NOT NULL,
            parent_run_id TEXT, status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 4),
            current_pass INTEGER NOT NULL CHECK(current_pass>=0), started_at INTEGER NOT NULL,
            checkpoint_at INTEGER NOT NULL, stop_at INTEGER, ended_at INTEGER, end_reason INTEGER CHECK(end_reason BETWEEN 0 AND 3),
            active_slot INTEGER CHECK(active_slot=1), payload TEXT NOT NULL CHECK(json_valid(payload) AND json_type(payload)='object'),
            UNIQUE(conversation_id,id), UNIQUE(conversation_id,active_slot),
            CHECK((status IN (0,1) AND active_slot IS NOT NULL AND ended_at IS NULL AND end_reason IS NULL)
                OR (status IN (2,3,4) AND active_slot IS NULL AND ended_at IS NOT NULL AND end_reason IS NOT NULL)),
            CHECK(status<>1 OR stop_at IS NOT NULL), CHECK(parent_run_id IS NULL OR parent_run_id<>id),
            FOREIGN KEY(conversation_id) REFERENCES conversations(id),
            FOREIGN KEY(conversation_id,parent_run_id) REFERENCES runs(conversation_id,id) DEFERRABLE INITIALLY DEFERRED)
        """,
        """
        CREATE TABLE messages (
            id TEXT PRIMARY KEY NOT NULL CHECK(length(trim(id))>0), conversation_id TEXT NOT NULL, parent_id TEXT,
            run_id TEXT NOT NULL, run_sequence INTEGER NOT NULL CHECK(run_sequence>=0), consumed_at_pass INTEGER,
            role INTEGER NOT NULL CHECK(role BETWEEN 0 AND 2), status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 6),
            timestamp INTEGER NOT NULL, model_name TEXT, payload TEXT NOT NULL CHECK(json_valid(payload) AND json_type(payload)='object'),
            UNIQUE(conversation_id,id), UNIQUE(run_id,run_sequence), CHECK(parent_id IS NULL OR parent_id<>id),
            CHECK(consumed_at_pass IS NULL OR (consumed_at_pass>=0 AND role=0)),
            FOREIGN KEY(conversation_id,run_id) REFERENCES runs(conversation_id,id),
            FOREIGN KEY(conversation_id,parent_id) REFERENCES messages(conversation_id,id) DEFERRABLE INITIALLY DEFERRED)
        """,
        """
        CREATE TABLE message_selections (
            conversation_id TEXT NOT NULL, parent_id TEXT, child_id TEXT NOT NULL,
            FOREIGN KEY(conversation_id) REFERENCES conversations(id),
            FOREIGN KEY(conversation_id,child_id) REFERENCES messages(conversation_id,id),
            FOREIGN KEY(conversation_id,parent_id) REFERENCES messages(conversation_id,id))
        """,
        """
        CREATE UNIQUE INDEX message_selection_parent ON message_selections(conversation_id,ifnull(parent_id,''))
        """,
        """
        CREATE TABLE run_selections (
            conversation_id TEXT NOT NULL, parent_id TEXT, child_id TEXT NOT NULL,
            FOREIGN KEY(conversation_id) REFERENCES conversations(id),
            FOREIGN KEY(conversation_id,child_id) REFERENCES runs(conversation_id,id),
            FOREIGN KEY(conversation_id,parent_id) REFERENCES runs(conversation_id,id))
        """,
        """
        CREATE UNIQUE INDEX run_selection_parent ON run_selections(conversation_id,ifnull(parent_id,''))
        """,
        """
        CREATE TABLE automation_state (
            id INTEGER PRIMARY KEY CHECK(id=1), payload TEXT NOT NULL CHECK(json_valid(payload) AND json_type(payload)='object'))
        """,
        """
        CREATE TABLE composer_drafts (
            owner TEXT PRIMARY KEY NOT NULL CHECK(length(trim(owner))>0),
            payload TEXT NOT NULL CHECK(json_valid(payload) AND json_type(payload)='object'))
        """,
        """
        CREATE TABLE sync_roots (
            root TEXT PRIMARY KEY NOT NULL CHECK(length(root)=64),
            pair TEXT NOT NULL CHECK(length(pair)=64),
            conversation_id TEXT REFERENCES conversations(id) ON DELETE SET NULL,
            UNIQUE(pair,conversation_id))
        """,
        """
        CREATE TABLE sync_nodes (
            root TEXT NOT NULL REFERENCES sync_roots(root),
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            kind INTEGER NOT NULL CHECK(kind IN (0,1)),
            local_id TEXT NOT NULL, portable TEXT NOT NULL UNIQUE CHECK(length(portable)=64),
            commitment BLOB NOT NULL CHECK(length(commitment)=32),
            PRIMARY KEY(root,kind,local_id))
        """,
        """
        CREATE TABLE sync_full (
            root TEXT PRIMARY KEY NOT NULL REFERENCES sync_roots(root))
        """,
        """
        CREATE TABLE sync_details (
            portable TEXT PRIMARY KEY NOT NULL REFERENCES sync_nodes(portable) ON DELETE CASCADE,
            wire TEXT NOT NULL CHECK(json_valid(wire) AND json_type(wire)='object'),
            commitment BLOB NOT NULL CHECK(length(commitment)=32))
        """,
        """
        CREATE TABLE sync_states (
            root TEXT PRIMARY KEY NOT NULL REFERENCES sync_roots(root),
            state TEXT NOT NULL CHECK(json_valid(state) AND json_extract(state,'$.root')=root),
            paused INTEGER NOT NULL DEFAULT 0 CHECK(paused IN (0,1)),
            eviction INTEGER NOT NULL DEFAULT 0 CHECK(eviction BETWEEN 0 AND 2),
            empty INTEGER NOT NULL DEFAULT 0 CHECK(empty IN (0,1)))
        """,
        """
        CREATE TABLE sync_recovery (
            conversation_id TEXT PRIMARY KEY NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            root TEXT NOT NULL REFERENCES sync_roots(root))
        """,
        """
        CREATE VIEW sync_hidden AS
            SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
            WHERE conversation_id IS NOT NULL AND (eviction<>0 OR empty=1 OR json_extract(state,'$.deleted')>0)
            UNION ALL SELECT conversation_id FROM sync_recovery
        """,
        """
        CREATE TABLE sync_trash_clock (
            root TEXT PRIMARY KEY NOT NULL REFERENCES sync_states(root) ON DELETE CASCADE,
            ticks INTEGER NOT NULL CHECK(ticks>=0),
            elapsed INTEGER NOT NULL CHECK(elapsed BETWEEN 0 AND 2592000000))
        """,
        """
        CREATE TABLE sync_media (
            portable TEXT NOT NULL REFERENCES sync_details(portable) ON DELETE CASCADE,
            hash TEXT NOT NULL CHECK(length(hash)=64 AND hash NOT GLOB '*[^a-f0-9]*'),
            size INTEGER NOT NULL CHECK(size BETWEEN -1 AND 134217728),
            PRIMARY KEY(portable,hash))
        """,
        """
        CREATE TABLE sync_prior_facts (
            portable TEXT PRIMARY KEY NOT NULL REFERENCES sync_nodes(portable) ON DELETE CASCADE,
            commitment BLOB NOT NULL CHECK(length(commitment)=32))
        """,
        """
        CREATE TABLE sync_members (
            root TEXT NOT NULL REFERENCES sync_roots(root),
            member TEXT NOT NULL CHECK(length(member)=64),
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            plan TEXT NOT NULL CHECK(json_valid(plan)),
            PRIMARY KEY(root,member), UNIQUE(root,conversation_id))
        """
    ];

    public SqliteConversationStore(string databasePath) : this(databasePath, TimeProvider.System) { }

    public SqliteConversationStore(string databasePath, TimeProvider clock)
    {
        syncClock = clock ?? throw new ArgumentNullException(nameof(clock));
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Database path must be absolute.", nameof(databasePath));
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            Recovery = new(gate, connection, PublishConversationChange);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA user_version";
                long existing = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                if (existing is >= 1 and < SchemaVersion) CreateMigrationBackup(databasePath, existing);
            }
            using var transaction = connection.BeginTransaction();
            long version = ScalarLong(transaction, "PRAGMA user_version");
            if (version == 0)
            {
                if (ScalarLong(transaction, "SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'") != 0)
                    throw new InvalidDataException("Unversioned nonempty database is not an Agora storage database.");
                foreach (var statement in Schema) Execute(transaction, statement);
                Execute(transaction, $"PRAGMA user_version={SchemaVersion}");
            }
            else if (version is >= 1 and < SchemaVersion)
            {
                int priorCount = version switch { 1 => 7, 2 => 8, 3 => 9, 4 => 11, 5 => 13, 6 => 16, 7 => 17, 8 => 18, _ => 19 };
                ValidateSchema(transaction, Schema[..priorCount]);
                foreach (var statement in Schema[priorCount..]) Execute(transaction, statement);
                Execute(transaction, $"PRAGMA user_version={SchemaVersion}");
            }
            else if (version != SchemaVersion)
                throw new InvalidDataException("Unsupported Agora storage schema version.");
            ValidateSchema(transaction, Schema);
            using (var command = Command(transaction, "PRAGMA quick_check"))
                if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("SQLite integrity check failed.");
            using (var command = Command(transaction, "PRAGMA foreign_key_check"))
            using (var reader = command.ExecuteReader())
                if (reader.Read()) throw new InvalidDataException("SQLite foreign key check failed.");
            transaction.Commit();
            // Write-ahead logging keeps every checkpoint commit cheap: the rollback
            // journal fsync path cost about 20 ms per write on the streaming cadence.
            // Applied after validation so a rejected file is never rewritten.
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL";
                command.ExecuteScalar();
                command.CommandText = "PRAGMA synchronous=NORMAL";
                command.ExecuteNonQuery();
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void CreateMigrationBackup(string databasePath, long version)
    {
        var backupPath = databasePath + ".v" + version + "-" + Guid.NewGuid().ToString("N") + ".backup.sqlite";
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        backup.Open();
        connection.BackupDatabase(backup);
    }

    private void ValidateSchema(SqliteTransaction transaction, IEnumerable<string> expected)
    {
        var actual = new List<string>();
        using (var command = Command(transaction, "SELECT sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY sql"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) actual.Add(reader.GetString(0));
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Agora storage schema does not match its version.");
    }

    public IReadOnlyList<ConversationFootprint> ReadFootprints() => ReadFootprints(out _, CancellationToken.None);

    public IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token) =>
        new ConversationFootprintReader(connection.DataSource, MediaDirectory).Read(out mediaBytes, token);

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
                ReadSelections(transaction, "message_selections", conversationId), ReadSelections(transaction, "run_selections", conversationId));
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

    private List<BranchSelection> ReadSelections(SqliteTransaction transaction, string table, string conversationId)
    {
        using var command = Command(transaction, $"SELECT parent_id,child_id FROM {table} WHERE conversation_id=$c ORDER BY parent_id", ("$c", conversationId));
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
