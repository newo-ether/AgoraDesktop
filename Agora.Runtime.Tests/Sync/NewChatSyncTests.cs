using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class NewChatSyncTests
{
    private const string Owner = "new-chat";
    private static readonly string Pair = new('a', 64);
    private static readonly NewChatPolicy Auto = new(Pair, "Android", true, true);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task FirstSendCommitsOnlyTheChosenScope(bool automatic, bool? choice, bool expected)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var store = runtime.Store;
        Assert.Empty(store.NewChatSync.DefaultPair);
        SqliteConversationSyncTests.Send(store, "older", "previous");
        store.ConfigureNewChatSync(Auto with { Automatic = automatic });
        if (choice.HasValue) runtime.ChooseNewChatSync(Owner, choice.Value ? Pair : "", token: TestContext.Current.CancellationToken);
        runtime.WriteComposerText(Owner, "first");
        var input = runtime.FreezeComposerInput(Owner);
        Assert.Empty(store.SharedSync(Pair));
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var receipt = await runtime.SendComposerInputAsync(input, "created", new(server.Endpoint, "model"), Token);
        Assert.True(await receipt.Run!.Acceptance.WaitAsync(Token));
        Assert.Equal(expected, store.ActiveSyncRoot(Pair, "created") != null);
        Assert.Null(store.ActiveSyncRoot(Pair, "older"));
        var fresh = store.ReadComposerDraft(Owner);
        Assert.Null(fresh.SyncPair);
        Assert.False(fresh.ExplicitSyncChoice);
        Assert.Equal(automatic, store.NewChatSync.Choice(fresh) != "");
        Assert.Equal(RunStatus.Completed, (await receipt.Run.Completion.WaitAsync(Token)).Status);
        Assert.Equal(expected ? 1 : 0, store.ExportSync(Pair).Count);
    }

    [Fact]
    public async Task RollbackKeepsDraftAndNeverPublishesAnEmptyRoot()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Store.ConfigureNewChatSync(Auto);
        runtime.WriteComposerText(Owner, "draft");
        using (var db = SqliteStorageSchemaTests.Open(paths.Database))
            SqliteStorageSchemaTests.Sql(db, "CREATE TRIGGER draft_fail BEFORE UPDATE ON composer_drafts BEGIN SELECT RAISE(ABORT,'injected'); END");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => runtime.SendComposerInputAsync(
            runtime.FreezeComposerInput(Owner), "new", new(new Uri("http://127.0.0.1:1"), "model"), Token));
        Assert.Empty(runtime.Store.SharedSync(Pair));
        Assert.Null(runtime.Store.ReadSnapshot("new"));
        Assert.Equal(Pair, runtime.ReadComposerDraft(Owner).SyncPair);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedOrReplacedRecipientRequiresReview(bool replaced)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Store.ConfigureNewChatSync(Auto);
        runtime.WriteComposerText(Owner, "draft");
        var frozen = runtime.FreezeComposerInput(Owner);
        runtime.Store.ConfigureNewChatSync(replaced ? Auto with { Pair = new string('b', 64) } : Auto with { Enabled = false });
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => runtime.SendComposerInputAsync(
            frozen, "new", new(new Uri("http://127.0.0.1:1"), "model"), Token));
        Assert.Null(runtime.Store.ReadSnapshot("new"));
        Assert.Equal("draft", runtime.ReadComposerDraft(Owner).Text);
        Assert.Equal("", runtime.ChooseNewChatSync(Owner, "", token: TestContext.Current.CancellationToken).SyncPair);
    }

    [Fact]
    public void ResumingTheSameDeviceRequiresFreshConsentForPendingSharedDrafts()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        store.ConfigureNewChatSync(Auto);
        var pending = store.UpdateComposerDraft(Owner, d => d with { Text = "review" });
        var paused = Auto with { Enabled = false, Generation = 1 };
        store.ConfigureNewChatSync(paused);
        Assert.Empty(paused.DefaultPair);
        store.ConfigureNewChatSync(paused with { Enabled = true });
        var resumed = store.NewChatSync;
        Assert.False(resumed.Allows(resumed.Choice(pending)));
        Assert.Throws<SyncScopeChangedException>(() => store.ChooseNewChatSync(Owner, Pair, token: TestContext.Current.CancellationToken));
        Assert.Equal(resumed.DefaultPair, store.ChooseNewChatSync(Owner, resumed.DraftKey!, token: TestContext.Current.CancellationToken).SyncPair);
    }

    [Fact]
    public async Task CoalescedInputAndRestoredDraftDoNotInheritALaterPreference()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            var epoch = runtime.Store.CaptureDraftEpoch(Owner);
            runtime.DraftWriter.Queue(Owner, "h", epoch);
            runtime.Store.ConfigureNewChatSync(Auto);
            runtime.DraftWriter.Queue(Owner, "hello", epoch);
            Assert.Equal("", (await runtime.DraftWriter.FreezeAsync(Owner, epoch)).SyncPair);
        }
        await using var reopened = new DesktopRuntime(paths);
        reopened.Store.ConfigureNewChatSync(Auto);
        Assert.Equal("", reopened.FreezeComposerInput(Owner).SyncPair);
        Assert.Equal("", Auto.Choice(new ComposerDraft(1, 1, "legacy", [])));
        Assert.Null(reopened.WriteComposerText("task", "scheduled").SyncPair);
        string web = "web-" + new string('F', 64) + "-draft";
        Assert.Equal(Pair, reopened.WriteComposerText(web, "browser").SyncPair);
        Assert.Equal("", reopened.ChooseNewChatSync(web, "", token: TestContext.Current.CancellationToken).SyncPair);
        Assert.Throws<ArgumentException>(() => reopened.ChooseNewChatSync("task", Pair, token: TestContext.Current.CancellationToken));
    }
}
