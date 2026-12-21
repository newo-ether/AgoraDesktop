using System.Text.Json;
using Agora.Runtime.Sync;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteConversationSyncTests(ITestOutputHelper output)
{
    private static readonly string Pair = new('a', 64);
    private static readonly string OtherPair = new('b', 64);

    internal static void Send(SqliteConversationStore store, string conversation, string prefix,
        string? parent = null, string? parentRun = null, string? payload = null, bool settle = true)
    {
        var run = prefix + "run";
        var user = prefix + "user";
        var answer = prefix + "answer";
        var input = new RunEffectIdentity(conversation, 1, run, 0, "input");
        var text = payload ?? JsonSerializer.Serialize(new
        {
            text = "same input 🙂", images = Array.Empty<string>(), attachmentMeta = "{\"items\":[]}"
        });
        var previous = store.ReadSnapshot(conversation);
        var created = previous is null
            ? new StoredConversation(conversation, "测试", "private-model", 1, 1,
                payload: new JsonObjectPayload("{\"draft\":\"private draft\"}"))
            : null;
        store.AdmitGraph(input, new StoredRun(run, conversation, parentRun, RunStatus.Active, 0, 1, 1),
            [new(user, conversation, parent, run, 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
                 consumedAtPass: 0, payload: new JsonObjectPayload(text)),
             new(answer, conversation, user, run, 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 2,
                 "GPT 6.3 Astra", payload: new JsonObjectPayload("{\"text\":\"\",\"signature\":\"private signature\"}"))],
            [new(parent, user), new(user, answer)], "private-model", 2, true, created, previous?.MessageSelections);
        if (!settle) return;
        var patch = new JsonObjectPayload("""
            {"text":"final","thoughts":"private thinking","segments":[{"type":"answer","content":"final"}]}
            """);
        Assert.True(store.FinishRun(input, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint(answer, StoredMessageStatus.Success, patch)], 3, false));
    }

    [Fact]
    public void DraftNeverInvalidatesSharedHistoryAndLargeTextIsUnchanged()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        var text = new string('x', 1024 * 1024) + "中🙂";
        Send(store, "c", "a", payload: JsonSerializer.Serialize(new
        {
            text, images = Array.Empty<string>(), attachmentMeta = "{\"items\":[]}"
        }));
        var root = store.ShareSync(Pair, "c");
        var notifications = new List<string>();
        store.Changed += notifications.Add;
        for (int i = 0; i < 4; i++) store.UpdateComposerDraft("c", d => d with { Text = $"private{i}" });
        Assert.Empty(notifications);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = store.ExportSyncRoot(Pair, root, null, allowPendingMedia: true)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        output.WriteLine($"SQLite repeated export allocated {allocated:N0} bytes");
        Assert.True(allocated < 12 * 1024 * 1024, $"Large message export allocated {allocated:N0} bytes");
        Assert.Contains(snapshot.Messages, m => m.Text == text);
        Assert.DoesNotContain(snapshot.Messages, m => m.Text.Contains("private3", StringComparison.Ordinal));
        Assert.Equal("private3", store.ReadComposerDraft("c").Text);
    }

    [Fact]
    public void VersionThreeUpgradeMakesAnExactBackupAndSharesNothing()
    {
        string path = DatabasePath();
        using (var original = new SqliteConversationStore(path)) Send(original, "c", "a");
        using (var raw = Open(path)) Sql(raw, RemoveSyncSchema + "PRAGMA user_version=3");
        using var upgraded = new SqliteConversationStore(path);
        Assert.Empty(upgraded.SharedSync(Pair));
        Assert.Empty(upgraded.ExportSync(Pair));
        Assert.Equal(2, upgraded.ReadSnapshot("c")!.Messages.Count);
        var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v3-*.backup.sqlite"));
        using var preserved = Open(backup);
        using var query = preserved.CreateCommand();
        query.CommandText = "PRAGMA user_version";
        Assert.Equal(3L, query.ExecuteScalar());
        query.CommandText = "SELECT count(*) FROM messages";
        Assert.Equal(2L, query.ExecuteScalar());
    }

    [Fact]
    public void ExplicitPairingStableAcrossRestartWithNoAccountDraftOrPrivateMetadata()
    {
        var path = DatabasePath();
        SyncChat sent;
        using (var local = new SqliteConversationStore(path))
        {
            Send(local, "private-id", "private");
            Send(local, "local-only", "second");
            Assert.Empty(local.ExportSync(Pair));
            var root = local.ShareSync(Pair, "private-id", full: false);
            Assert.Equal(root, local.ShareSync(Pair, "private-id", full: false));
            Assert.Empty(local.ExportSync(OtherPair));
            sent = Assert.Single(local.ExportSync(Pair));
            Assert.Equal(root, sent.Root);
            Assert.DoesNotContain("private", JsonSerializer.Serialize(sent));
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.Equal(JsonSerializer.Serialize(sent), JsonSerializer.Serialize(Assert.Single(reopened.ExportSync(Pair))));
        using var destination = new SqliteConversationStore(DatabasePath());
        Assert.True(destination.ApplySync(Pair, sent));
        Assert.False(destination.ApplySync(Pair, sent));
        Assert.Throws<InvalidDataException>(() => destination.ApplySync(OtherPair, sent));
        var remote = Assert.Single(destination.ReadConversations());
        Assert.Null(remote.ModelId);
        Assert.NotEqual("private-id", remote.Id);
        Assert.Equal("测试", remote.Title);
        Assert.All(destination.ReadSnapshot(remote.Id)!.Runs, run => Assert.False(run.IsLive));
        Assert.Equal(JsonSerializer.Serialize(sent), JsonSerializer.Serialize(Assert.Single(destination.ExportSync(Pair))));
    }

    [Fact]
    public void OfflineContinuationConvergesWithoutChangingEitherCursor()
    {
        using var left = new SqliteConversationStore(DatabasePath());
        using var right = new SqliteConversationStore(DatabasePath());
        Send(left, "c", "initial");
        left.ShareSync(Pair, "c", full: false);
        var initial = Assert.Single(left.ExportSync(Pair));
        Assert.True(right.ApplySync(Pair, initial with { Messages = initial.Messages.Reverse().ToArray() }));
        var remote = Assert.Single(right.ReadConversations());
        var parent = right.ReadSnapshot(remote.Id)!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Send(left, "c", "left", "initialanswer", "initialrun");
        Send(right, remote.Id, "right", parent.Id, parent.RunId);
        var first = Assert.Single(left.ExportSync(Pair));
        var second = Assert.Single(right.ExportSync(Pair));
        Assert.True(left.ApplySync(Pair, second));
        Assert.True(right.ApplySync(Pair, first));
        Assert.False(left.ApplySync(Pair, initial));
        var leftHistory = left.ReadSnapshot("c")!;
        var rightHistory = right.ReadSnapshot(remote.Id)!;
        Assert.Equal(6, leftHistory.Messages.Count);
        Assert.Contains(new BranchSelection("initialanswer", "leftuser"), leftHistory.MessageSelections);
        Assert.Contains(new BranchSelection(parent.Id, "rightuser"), rightHistory.MessageSelections);
        Assert.Contains(new BranchSelection("initialrun", "leftrun"), leftHistory.RunSelections);
        Assert.Contains(new BranchSelection(parent.RunId, "rightrun"), rightHistory.RunSelections);
        Assert.Equal(JsonSerializer.Serialize(left.ExportSync(Pair)), JsonSerializer.Serialize(right.ExportSync(Pair)));
        Assert.All(rightHistory.Runs, run => Assert.False(run.IsLive));
    }

    [Fact]
    public void DeletedUnsharedAndReusedRootsNeverAcceptReplay()
    {
        var path = DatabasePath();
        SyncChat first;
        SyncChat second;
        using (var store = new SqliteConversationStore(path))
        {
            Send(store, "c", "first");
            store.ShareSync(Pair, "c", full: false);
            first = Assert.Single(store.ExportSync(Pair));
            store.UnshareSync(Pair, "c");
            Assert.Empty(store.SharedSync(Pair));
            Assert.Empty(store.ExportSync(Pair));
            Assert.NotEqual(first.Root, store.ShareSync(Pair, "c", full: false));
            second = Assert.Single(store.ExportSync(Pair));
            Assert.True(store.DeleteConversation(store.ReadSnapshot("c")!.Conversation));
            Assert.Empty(store.SharedSync(Pair));
        }
        using var reopened = new SqliteConversationStore(path);
        Send(reopened, "c", "new");
        Assert.Throws<InvalidDataException>(() => reopened.ApplySync(Pair, first));
        Assert.Throws<InvalidDataException>(() => reopened.ApplySync(Pair, second));
        Assert.Empty(reopened.ExportSync(Pair));
        Assert.Equal(2, reopened.ReadSnapshot("c")!.Messages.Count);
    }

    [Fact]
    public void ForgetRetiresOnlyOnePairAndReshareGeneratesFreshIdentities()
    {
        var path = DatabasePath();
        SyncChat[] before;
        using (var store = new SqliteConversationStore(path))
        {
            Send(store, "a", "first");
            Send(store, "b", "second");
            Send(store, "c", "third");
            store.ShareSync(Pair, "a", full: false);
            store.ShareSync(Pair, "b", full: false);
            Assert.ThrowsAny<InvalidOperationException>(() => store.ShareSync(OtherPair, "b", full: false));
            store.ShareSync(OtherPair, "c", full: false);
            before = store.ExportSync(Pair).ToArray();
            Assert.Equal(2, before.Length);
            store.ForgetSync(Pair);
            store.ForgetSync(Pair);
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.Empty(reopened.SharedSync(Pair));
        Assert.Single(reopened.ExportSync(OtherPair));
        Assert.Equal(3, reopened.ReadConversations().Count);
        foreach (var previous in before)
            Assert.Throws<InvalidDataException>(() => reopened.ApplySync(Pair, previous));
        string root = reopened.ShareSync(Pair, "b", full: false);
        Assert.DoesNotContain(root, before.Select(c => c.Root));
        var oldIds = before.SelectMany(c => c.Messages).Select(m => m.Id);
        Assert.Empty(Assert.Single(reopened.ExportSync(Pair)).Messages.Select(m => m.Id).Intersect(oldIds));
    }

    [Fact]
    public void DeletedBranchAndActiveGenerationDoNotBlockOtherRootsOrResurrectOnReplay()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "c", "first");
        Send(store, "c", "other");
        store.ShareSync(Pair, "c", full: false);
        var original = Assert.Single(store.ExportSync(Pair));
        var before = store.ReadSnapshot("c")!;
        Assert.True(store.DeleteMessageBranch("c", before.Messages.Single(m => m.Id == "otheruser"),
            before.MessageSelections, 100));
        Send(store, "busy", "b");
        store.ShareSync(Pair, "busy", full: false);
        var busy = Assert.Single(store.ExportSync(Pair));
        Send(store, "busy", "live", settle: false);
        Send(store, "ready", "ready");
        var available = store.ShareSync(Pair, "ready", full: false);
        Assert.Equal(available, Assert.Single(store.ExportSync(Pair)).Root);
        Assert.ThrowsAny<InvalidOperationException>(() => store.ApplySync(Pair, original));
        Assert.ThrowsAny<InvalidOperationException>(() => store.ApplySync(Pair, busy));
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
        Assert.Single(store.ReadSnapshot("busy")!.Runs, r => r.IsLive);
    }

    [Theory]
    [InlineData("{\"text\":\"text\",\"images\":[\"file\"]}")]
    [InlineData("{\"text\":\"text\",\"attachmentMeta\":\"{\\\"items\\\":[{}]}\"}")]
    [InlineData("{\"text\":\"text\",\"segments\":[{\"type\":\"tool\"}]}")]
    [InlineData("{\"text\":\"text\",\"source\":\"subagent\"}")]
    public void UnsupportedContentRollsBackTheEntireGrant(string payload)
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "c", "first", payload: payload);
        Assert.ThrowsAny<InvalidOperationException>(() => store.ShareSync(Pair, "c", full: false));
        Assert.Empty(store.SharedSync(Pair));
    }

    [Fact]
    public void ForgedAndPartialGraphsDoNotCreateOrOverwriteHistory()
    {
        using var source = new SqliteConversationStore(DatabasePath());
        using var target = new SqliteConversationStore(DatabasePath());
        Send(source, "c", "first");
        source.ShareSync(Pair, "c", full: false);
        var chat = Assert.Single(source.ExportSync(Pair));
        var user = chat.Messages.Single(m => m.Role == 0);
        var model = chat.Messages.Single(m => m.Role == 1);
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with { Messages = [model] }));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with
            { Messages = [model, user with { ParentId = model.Id }] }));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with
            { Runs = [chat.Runs.Single() with { Status = 0 }] }));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with
            { Runs = [.. chat.Runs, new SyncRun(new string('d', 64), null, 2, 1, 1)] }));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with
            { Messages = [user, model with { Text = new string('答', 140_000) }] }));
        Assert.Empty(target.ReadConversations());
        Assert.Empty(target.SharedSync(Pair));
        Assert.True(target.ApplySync(Pair, chat));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with
            { Messages = [user, model with { Text = "changed" }] }));
        Assert.Throws<InvalidDataException>(() => target.ApplySync(Pair, chat with { Root = new string('c', 64) }));
        Assert.Equal(JsonSerializer.Serialize(chat), JsonSerializer.Serialize(Assert.Single(target.ExportSync(Pair))));
    }

    [Fact]
    public void MultiPagePairAcceptsIncomingAndLocalRootsWithoutOrphans()
    {
        using var source = new SqliteConversationStore(DatabasePath());
        Send(source, "original", "a");
        source.ShareSync(Pair, "original", full: false);
        var chat = Assert.Single(source.ExportSync(Pair));
        var file = DatabasePath();
        using var destination = new SqliteConversationStore(file);
        using (var raw = Open(file))
        {
            Sql(raw, $$"""
                WITH RECURSIVE ids(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM ids WHERE n<128)
                INSERT INTO conversations SELECT CAST(n AS TEXT),'title',NULL,1,1,0,'{}' FROM ids;
                INSERT INTO sync_roots SELECT printf('%064x',CAST(id AS INTEGER)),'{{Pair}}',id FROM conversations
                """);
        }
        Assert.True(destination.ApplySync(Pair, chat));
        Assert.False(destination.ApplySync(Pair, chat));
        Assert.Equal(129, destination.ReadConversations().Count);
        Send(destination, "new", "extra");
        var added = destination.ShareSync(Pair, "new");
        Assert.Equal(130, destination.SharedSync(Pair).Count);
        Assert.Equal("new", destination.SyncConversationId(Pair, added));
        Assert.Null(destination.SyncConversationId(new string('e', 64), added));
        destination.UnshareSync(Pair, "new");
        Assert.Null(destination.SyncConversationId(Pair, added));
        Assert.False(destination.CanReceiveFull(Pair, added));
        Assert.False(destination.ApplySync(Pair, chat));
        Assert.Equal(129, destination.SharedSync(Pair).Count);
        Assert.Equal(130, destination.ReadConversations().Count);
    }

    [Fact]
    public void FaultBetweenWritesRollsBackBothHistoryAndBindings()
    {
        using var source = new SqliteConversationStore(DatabasePath());
        var path = DatabasePath();
        using var target = new SqliteConversationStore(path);
        Send(source, "c", "first");
        source.ShareSync(Pair, "c", full: false);
        var chat = Assert.Single(source.ExportSync(Pair));
        using var raw = Open(path);
        Sql(raw, "CREATE TRIGGER fault AFTER INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => target.ApplySync(Pair, chat));
        Assert.Empty(target.ReadConversations());
        Assert.Empty(target.SharedSync(Pair));
        Sql(raw, "DROP TRIGGER fault");
        Assert.True(target.ApplySync(Pair, chat));
        Assert.False(target.ApplySync(Pair, chat));
    }
}
