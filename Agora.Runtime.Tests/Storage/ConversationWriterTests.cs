using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageAdmissionTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class ConversationWriterTests
{
    [Fact]
    public async Task AdmissionGrantAndDraftRollbackTogetherAndPublishOnlyCommittedState()
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        string pair = new('a', 64);
        store.ConfigureNewChatSync(new(pair, "test", true, true));
        const string owner = "new-chat";
        var draft = store.UpdateComposerDraft(owner, old => old with { Text = "input" });
        Assert.Equal(pair, draft.SyncPair);
        var input = new DraftConsumption(owner, draft.TextRevision, draft.Text, [], draft.SyncPair);
        var chat = new StoredConversation("c", "new", null, 1, 1);
        void Admit() => store.CommitAdmission(Input(), Run(), Messages(), Selections(), "model", 20, true, chat, null, input);

        // Fail the very last write, after the grant, graph, input plan and selections.
        using (var db = Open(path))
            Sql(db, "CREATE TRIGGER reject_consume BEFORE UPDATE ON composer_drafts BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(Admit);
        Assert.Null(store.ReadSnapshot("c"));
        Assert.False(store.HasSyncBinding("c"));
        Assert.Equal("input", store.ReadComposerDraft(owner).Text);
        using (var db = Open(path)) Sql(db, "DROP TRIGGER reject_consume");

        using var reader = new SqliteConversationStore(path);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += _ => throw new InvalidOperationException("isolated observer");
        store.Changed += id => seen.TrySetResult(id);
        Admit();
        Assert.Equal("c", await seen.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal("r", Assert.Single(reader.ReadSnapshot("c")!.Runs).Id);
        Assert.NotNull(reader.ActiveSyncRoot(pair, "c"));
        Assert.Empty(reader.ReadComposerDraft(owner).Text);
    }

    [Fact]
    public void FailedDeletionKeepsEpochAndDraftUntilSuccessfulRetry()
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        SeedConversation(path);
        var chat = store.ReadChatHeader("c")!;
        long epoch = store.CaptureDraftEpoch("c");
        store.UpdateComposerDraft("c", state => state with { Text = "saved" });
        using (var db = Open(path))
            Sql(db, "CREATE TRIGGER reject_delete BEFORE DELETE ON conversations BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => store.DeleteConversation(chat));
        Assert.Equal("saved", store.ReadComposerDraft("c").Text);
        Assert.Equal(epoch, store.CaptureDraftEpoch("c"));
        using (var db = Open(path)) Sql(db, "DROP TRIGGER reject_delete");
        Assert.True(store.DeleteConversation(chat));
        Assert.NotEqual(epoch, store.CaptureDraftEpoch("c"));
        Assert.Null(store.TryWriteComposerText("c", "late", epoch, token: TestContext.Current.CancellationToken));
        Assert.Empty(store.ReadComposerDraft("c").Text);
    }
}
