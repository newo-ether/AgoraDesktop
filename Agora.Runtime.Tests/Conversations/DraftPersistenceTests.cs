using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DraftPersistenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BurstWhileDatabaseIsLockedFreezesExactRevisionAndKeepsFollowingText()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var writer = runtime.DraftWriter;
        long epoch = runtime.Store.CaptureDraftEpoch("a");
        using var connection = SqliteStorageSchemaTests.Open(runtime.Paths.Database);
        using var transaction = connection.BeginTransaction();
        await Task.Run(() =>
        {
            for (int i = 0; i < 100; i++) writer.Queue("a", $"text {i}", epoch);
        }, Token).WaitAsync(TimeSpan.FromSeconds(2), Token);
        var freeze = writer.FreezeAsync("a", epoch);
        writer.Queue("a", "next", epoch);
        await Task.Delay(140, Token);
        Assert.False(freeze.IsCompleted);
        Assert.Equal("next", writer.PendingText("a", epoch));
        transaction.Rollback();
        var frozen = await freeze.WaitAsync(Token);
        Assert.Equal("text 99", frozen.Text);
        await writer.FlushAsync().WaitAsync(Token);
        Assert.True(runtime.ReadComposerDraft("a").TextRevision < 100);
        runtime.Store.ConsumeComposerDraft(new DraftConsumption("a", frozen.TextRevision, frozen.Text, []));
        Assert.Equal("next", runtime.ReadComposerDraft("a").Text);
    }

    [Fact]
    public async Task CloseFlushesEveryOwnerAndAnImmediateSwitchStillSeesTheLatestText()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            foreach (var owner in new[] { "first", "second", "new-chat" })
            {
                long epoch = runtime.Store.CaptureDraftEpoch(owner);
                runtime.DraftWriter.Queue(owner, owner, epoch);
                Assert.Equal(owner, runtime.DraftWriter.PendingText(owner, epoch) ?? runtime.ReadComposerDraft(owner).Text);
            }
        }
        await using var reopened = new DesktopRuntime(paths);
        foreach (var owner in new[] { "first", "second", "new-chat" })
            Assert.Equal(owner, reopened.ReadComposerDraft(owner).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingFinalBranchOrWholeChatRetiresTheMailboxAndTaskHistory(bool branch)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var source = Path.Combine(runtime.Paths.Root, "history.json");
        await File.WriteAllTextAsync(source, """
            [{"uuid":"c","name":"Sample","chat_messages":[{"uuid":"a","sender":"human","text":"Hello"}]}]
            """, Token);
        using var prepared = await ExternalHistory.PrepareAsync(source, true, Path.Combine(runtime.Paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);
        var chat = Assert.Single(runtime.Store.ReadConversations());
        var session = runtime.Host.OpenConversation(chat.Id);
        var epoch = runtime.Store.CaptureDraftEpoch(chat.Id);
        var now = DateTimeOffset.UtcNow;
        var automation = runtime.Automation;
        automation.SaveTask(new("task", "test", "test", "", null, "", "", "UTC"), now);
        Assert.True(automation.ClaimTask(Assert.Single(automation.Tasks), chat.Id, now, true));
        automation.Finish("task", "task", chat.Id, "completed", null, null, now);
        Assert.Single(automation.History);
        if (branch)
        {
            var graph = runtime.Store.ReadSnapshot(chat.Id)!;
            Assert.True(await runtime.Branches.DeleteAsync(chat.Id, graph.Messages.Single(m => m.ParentId is null), graph.MessageSelections, Token));
        }
        else await runtime.DeleteConversationTreeAsync(chat);
        Assert.Empty(automation.History);
        Assert.Single(automation.Tasks);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadStateAsync());
        Assert.NotSame(session, runtime.Host.OpenConversation(chat.Id));
        runtime.DraftWriter.Queue(chat.Id, "stale", epoch);
        await runtime.DraftWriter.FlushAsync().WaitAsync(Token);
        Assert.Empty(runtime.ReadComposerDraft(chat.Id).Text);
    }
}
