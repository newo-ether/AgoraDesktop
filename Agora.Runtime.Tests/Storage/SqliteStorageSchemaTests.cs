using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteStorageSchemaTests
{
    [Fact]
    public void FileSchemaReopensAndUnknownPayloadSurvivesSnapshots()
    {
        var path = DatabasePath();
        using (var store = new SqliteConversationStore(path)) Assert.Null(store.ReadSnapshot("c"));
        using (var raw = Open(path))
        {
            Sql(raw, "INSERT INTO conversations VALUES('c','title','model',1,2,0,'{\"draft\":\"text\",\"future\":{\"x\":[1,true]}}')");
            Sql(raw, "INSERT INTO runs VALUES('r','c',NULL,0,0,1,2,NULL,NULL,NULL,1,'{\"legacyAmbiguous\":false}')");
            Sql(raw, "INSERT INTO messages VALUES('m','c',NULL,'r',0,NULL,1,1,3,'other-model','{\"text\":\"partial\",\"signature\":\"opaque\"}')");
            Sql(raw, "INSERT INTO message_selections VALUES('c',NULL,'m'); INSERT INTO run_selections VALUES('c',NULL,'r')");
        }
        DurableGraphSnapshot snapshot;
        using (var store = new SqliteConversationStore(path)) snapshot = Assert.IsType<DurableGraphSnapshot>(store.ReadSnapshot("c"));
        Assert.Equal("title", snapshot.Conversation.Title);
        Assert.Equal("model", snapshot.Conversation.ModelId);
        Assert.Equal("text", snapshot.Conversation.Payload.Element.GetProperty("draft").GetString());
        Assert.True(snapshot.Conversation.Payload.Element.GetProperty("future").GetProperty("x")[1].GetBoolean());
        Assert.True(Assert.Single(snapshot.Runs).IsLive);
        var message = Assert.Single(snapshot.Messages);
        Assert.Equal("other-model", message.ModelName);
        Assert.Equal("opaque", message.Payload.Element.GetProperty("signature").GetString());
        Assert.Equal(new BranchSelection(null, "m"), Assert.Single(snapshot.MessageSelections));
        Assert.Equal(new BranchSelection(null, "r"), Assert.Single(snapshot.RunSelections));
        Assert.Throws<NotSupportedException>(() => ((IList<StoredMessage>)snapshot.Messages).Clear());
    }

    [Fact]
    public void DatabaseEnforcesLiveSlotSequencesOwnershipAndJsonShape()
    {
        var path = DatabasePath();
        using (var store = new SqliteConversationStore(path)) { }
        using var raw = Open(path);
        Sql(raw, "INSERT INTO conversations VALUES('c','title',NULL,1,1,0,'{}'); INSERT INTO conversations VALUES('other','other',NULL,1,1,0,'{}')");
        Sql(raw, "INSERT INTO runs VALUES('r','c',NULL,0,0,1,1,NULL,NULL,NULL,1,'{}')");
        string[] rejected = [
            "INSERT INTO runs VALUES('r2','c',NULL,0,0,1,1,NULL,NULL,NULL,1,'{}')",
            "INSERT INTO runs VALUES('bad','c',NULL,2,0,1,1,NULL,NULL,NULL,NULL,'{}')",
            "INSERT INTO runs VALUES('bad','c',NULL,1,0,1,1,NULL,NULL,NULL,1,'{}')",
            "INSERT INTO messages VALUES('bad','other',NULL,'r',0,NULL,1,1,1,NULL,'{}')",
            "INSERT INTO messages VALUES('bad','c',NULL,'r',0,NULL,1,1,1,NULL,'[]')",
            "INSERT INTO messages VALUES('bad','c',NULL,'r',-1,NULL,1,1,1,NULL,'{}')"
        ];
        foreach (var sql in rejected) Assert.Throws<SqliteException>(() => Sql(raw, sql));
        Sql(raw, "INSERT INTO messages VALUES('m','c',NULL,'r',0,NULL,1,1,1,NULL,'{}')");
        Assert.Throws<SqliteException>(() => Sql(raw, "INSERT INTO messages VALUES('m2','c',NULL,'r',0,NULL,1,1,1,NULL,'{}')"));
        Sql(raw, "INSERT INTO message_selections VALUES('c',NULL,'m')");
        Assert.Throws<SqliteException>(() => Sql(raw, "INSERT INTO message_selections VALUES('c',NULL,'m')"));
    }

    [Theory]
    [InlineData("PRAGMA user_version=99")]
    [InlineData("DROP TABLE message_selections")]
    [InlineData("CREATE TRIGGER unexpected AFTER INSERT ON conversations BEGIN SELECT 1; END")]
    public void UnknownVersionOrChangedSchemaFailsWithoutRebuilding(string mutation)
    {
        var path = DatabasePath();
        using (var store = new SqliteConversationStore(path)) { }
        using (var raw = Open(path)) Sql(raw, mutation);
        byte[] before = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => new SqliteConversationStore(path));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void VersionTenReopensWithEmptyProofsAndNativeWritesInvalidateOnlyTheirFamily()
    {
        var dir = Path.GetDirectoryName(DatabasePath())!;
        var pair = new string('b', 64);
        string path, root, other;
        using (var f = new StoreFixture(dir))
        {
            path = f.PathName;
            root = f.Seed(pair);
            other = f.Seed(pair);
            Assert.Equal(2, f.Store.ExportSync(pair).Count);
        }
        using (var raw = Open(path)) Sql(raw, RemoveProofSchema + "PRAGMA user_version=10");
        using (var migrated = new SqliteConversationStore(path))
        {
            Assert.Null(migrated.SyncProofs.Read(pair, root));
            foreach (var id in new[] { root, other })
            {
                string version = migrated.SyncProofs.Arm(pair, id);
                Assert.True(migrated.SyncProofs.Seal(pair, id, version, "valid"));
            }
        }
        using var store = new SqliteConversationStore(path);
        var proofs = store.SyncProofs;
        Assert.Equal("valid", proofs.Read(pair, root));
        Assert.Null(proofs.Read(new string('c', 64), root));
        using var writer = Open(path);
        string edit = $"UPDATE messages SET payload=json_set(payload,'$.text','new') WHERE conversation_id=(SELECT conversation_id FROM sync_roots WHERE root='{root}')";
        Sql(writer, "BEGIN; " + edit + "; ROLLBACK");
        Assert.Equal("valid", proofs.Read(pair, root));
        var fence = proofs.Arm(pair, root);
        Sql(writer, edit);
        Assert.False(proofs.Seal(pair, root, fence, "stale"));
        Assert.Null(proofs.Read(pair, root));
        Assert.Equal("valid", proofs.Read(pair, other));
        Sql(writer, $"UPDATE sync_states SET paused=1 WHERE root='{other}'");
        Assert.Null(proofs.Read(pair, other));
    }

    [Fact]
    public void VersionEightAddsPriorFactsWithoutDroppingMediaBindings()
    {
        string path = DatabasePath();
        using (var store = new SqliteConversationStore(path))
            Assert.True(store.ApplySync(new string('a', 64), SqliteConversationTreeTests.Tree(), true));
        using (var raw = Open(path))
            Sql(raw, RemovePriorFactsSchema + "PRAGMA user_version=8");
        using (var migrated = new SqliteConversationStore(path))
            Assert.Single(Assert.Single(migrated.ExportSync(new string('a', 64))).Blobs!);
        using var check = Open(path);
        using var cmd = check.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sync_media";
        Assert.Equal(2L, cmd.ExecuteScalar());
    }

    [Fact]
    public void VersionOneMigratesWithBackupAndPreservesGraph()
    {
        var path = DatabasePath();
        using (var store = new SqliteConversationStore(path)) { }
        using (var raw = Open(path))
        {
            Sql(raw, "INSERT INTO conversations VALUES('c','retained',NULL,1,2,0,'{\"future\":true}')");
            Sql(raw, "INSERT INTO runs VALUES('r','c',NULL,0,0,1,2,NULL,NULL,NULL,1,'{}')");
            Sql(raw, "INSERT INTO messages VALUES('m','c',NULL,'r',0,NULL,1,1,3,NULL,'{\"text\":\"partial\"}')");
            Sql(raw, "INSERT INTO message_selections VALUES('c',NULL,'m'); INSERT INTO run_selections VALUES('c',NULL,'r')");
            Sql(raw, RemoveSyncSchema + "DROP TABLE composer_drafts; DROP TABLE automation_state; PRAGMA user_version=1");
        }
        using (var store = new SqliteConversationStore(path))
        {
            var snapshot = Assert.IsType<DurableGraphSnapshot>(store.ReadSnapshot("c"));
            Assert.Equal("retained", snapshot.Conversation.Title);
            Assert.True(snapshot.Conversation.Payload.Element.GetProperty("future").GetBoolean());
            Assert.True(Assert.Single(snapshot.Runs).IsLive);
            Assert.Equal("partial", Assert.Single(snapshot.Messages).Payload.Element.GetProperty("text").GetString());
            Assert.Equal(new BranchSelection(null, "m"), Assert.Single(snapshot.MessageSelections));
            Assert.Equal(new BranchSelection(null, "r"), Assert.Single(snapshot.RunSelections));
        }
        using (var raw = Open(path))
        {
            using var version = raw.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            Assert.Equal(11L, version.ExecuteScalar());
            Sql(raw, "INSERT INTO automation_state VALUES(1,'{\"tasks\":[]}')");
            Assert.Throws<SqliteException>(() => Sql(raw, "UPDATE automation_state SET payload='[]'"));
        }
        var backupPath = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v1-*.backup.sqlite"));
        using (var backup = Open(backupPath))
        {
            using var command = backup.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Assert.Equal(1L, command.ExecuteScalar());
            command.CommandText = "SELECT title FROM conversations WHERE id='c'";
            Assert.Equal("retained", command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name='automation_state'";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        using (var reopened = new SqliteConversationStore(path)) Assert.NotNull(reopened.ReadSnapshot("c"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v1-*.backup.sqlite"));
    }

    [Fact]
    public void InvalidVersionOneSchemaIsBackedUpButNotMigrated()
    {
        var path = DatabasePath();
        using (var store = new SqliteConversationStore(path)) { }
        using (var raw = Open(path))
            Sql(raw, RemoveSyncSchema + "DROP TABLE composer_drafts; DROP TABLE automation_state; PRAGMA user_version=1; CREATE TRIGGER unexpected AFTER INSERT ON conversations BEGIN SELECT 1; END");
        var before = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => new SqliteConversationStore(path));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v1-*.backup.sqlite"));
    }

    [Fact]
    public void NonemptyUnversionedAndInvalidFilesAreNotReplaced()
    {
        var path = DatabasePath();
        using (var raw = Open(path)) Sql(raw, "CREATE TABLE private_data(value TEXT); INSERT INTO private_data VALUES('retained')");
        byte[] before = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => new SqliteConversationStore(path));
        Assert.Equal(before, File.ReadAllBytes(path));
        var invalid = DatabasePath();
        File.WriteAllText(invalid, "not a database");
        Assert.Throws<SqliteException>(() => new SqliteConversationStore(invalid));
        Assert.Equal("not a database", File.ReadAllText(invalid));
    }

    [Fact]
    public void RecordsCloneJsonAndRejectInvalidLifecycleValues()
    {
        var payload = new JsonObjectPayload("{\"unknown\":{\"items\":[1,2]}}");
        Assert.Equal(payload, new JsonObjectPayload(payload.Json));
        Assert.Equal(2, payload.Element.GetProperty("unknown").GetProperty("items")[1].GetInt32());
        Assert.Throws<ArgumentException>(() => new JsonObjectPayload("[]"));
        Assert.Throws<ArgumentException>(() => new StoredRun("r", "c", null, RunStatus.Completed, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => new StoredRun("r", "c", null, RunStatus.Stopping, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => new StoredRun("r", "c", null, RunStatus.Active, 0, 1, 1, endedAt: 1));
        Assert.Throws<ArgumentException>(() => new StoredMessage("m", "c", null, "r", 0, StoredMessageRole.Model,
            StoredMessageStatus.Success, 1, consumedAtPass: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StoredMessage("m", "c", null, "r", -1,
            StoredMessageRole.User, StoredMessageStatus.Success, 1));
        Assert.Throws<ArgumentException>(() => new SqliteConversationStore("relative.sqlite"));
        Assert.DoesNotContain(typeof(ConversationRuntimeReducer).Assembly.GetReferencedAssemblies(), name => name.Name == "Microsoft.Data.Sqlite");
    }

    internal static readonly string RemoveProofSchema = string.Concat(
        from table in new[] { "sync_roots", "sync_full", "sync_nodes", "sync_members", "sync_states", "sync_recovery",
            "sync_details", "sync_media", "sync_prior_facts", "conversations", "messages", "runs" }
        from op in new[] { "INSERT", "UPDATE", "DELETE" } select $"DROP TRIGGER proof_{table}_{op}; ") + "DROP INDEX sync_proof_owner; DROP TABLE sync_proofs; ";
    internal static readonly string RemovePriorFactsSchema = RemoveProofSchema + "DROP TABLE sync_members; DROP TABLE sync_prior_facts; ";
    internal static readonly string RemoveMediaSchema = RemovePriorFactsSchema + "DROP TABLE sync_media; ";
    internal static readonly string RemoveClockSchema = RemoveMediaSchema + "DROP TABLE sync_trash_clock; ";
    internal static readonly string RemoveStateSchema = RemoveClockSchema + "DROP VIEW sync_hidden; DROP TABLE sync_recovery; DROP TABLE sync_states; ";
    internal static readonly string RemoveRichSyncSchema = RemoveStateSchema + "DROP TABLE sync_details; DROP TABLE sync_full; ";
    internal static readonly string RemoveSyncSchema = RemoveRichSyncSchema + "DROP TABLE sync_nodes; DROP TABLE sync_roots; ";

    internal static string DatabasePath() =>
        Path.Combine(TestStorage.Root, Guid.NewGuid().ToString("N") + ".sqlite");
    internal static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, ForeignKeys = true, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
    internal static void Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
