using Agora.Execution;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenRecoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DesktopDataPaths Seed()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using var store = SqliteStorageCheckpointTests.Create(paths.Database);
        using var db = SqliteStorageSchemaTests.Open(paths.Database);
        foreach (var id in new[] { "child", "sibling", "unrelated", "cached" })
        {
            const string empty = "{}";
            var fields = id == "unrelated" ? "{}" : """
                {"origin":"subagent","parentConversationId":"c","subagentResultId":"old",
                 "subagentResultJson":"saved","subagentDeliveredResultId":"receipt","subagentResultStatus":"completed"}
                """;
            SqliteStorageSchemaTests.Sql(db, $"""
                INSERT INTO conversations VALUES('{id}','title','model',1,1,0,'{fields}');
                INSERT INTO runs VALUES('{id}-run','{id}',NULL,0,0,8,8,NULL,NULL,NULL,1,'{empty}');
                INSERT INTO messages VALUES('{id}-answer','{id}',NULL,'{id}-run',0,NULL,1,1,8,NULL,'{empty}');
                """);
        }
        return paths;
    }

    [Fact]
    public async Task ConcurrentNativeAndRemoteOpenRepairExactlyOnce()
    {
        await using var app = new DesktopRuntime(Seed());
        using var remote = new FiloSession(app);
        var command = System.Text.Json.JsonSerializer.SerializeToElement(new { op = "page", id = "c" });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Open(bool native)
        {
            await start.Task.WaitAsync(Token);
            if (native) await app.OpenAsync("c", Token);
            else await remote.DispatchAsync(command, Token);
        }
        var work = Enumerable.Range(0, 8).Select(i => Open(i % 2 == 0)).ToArray();
        start.SetResult();
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(RunEndReason.ProcessRecovered, app.Store.FindRun("c", "r")!.EndReason);
        Assert.True(app.Store.FindRun("unrelated", "unrelated-run")!.IsLive);
        var after = app.Store.ReadChatHeader("child");
        await remote.DispatchAsync(command, Token);
        Assert.Equal(after, app.Store.ReadChatHeader("child"));
    }

    [Fact]
    public async Task StaleFamilyCannotRepairReparentedChild()
    {
        var paths = Seed();
        await using var app = new DesktopRuntime(paths);
        var recovery = app.Store.Recovery;
        var family = recovery.ReadFamily("c");
        Assert.Contains("sibling", family.Children);
        using var db = SqliteStorageSchemaTests.Open(paths.Database);
        SqliteStorageSchemaTests.Sql(db, """
            UPDATE conversations SET payload=json_set(payload,'$.parentConversationId','unrelated')
            WHERE id='sibling'
            """);
        Assert.False(recovery.Validate("c", "sibling", family.Root, 99, _ => true));
        Assert.True(app.Store.FindRun("sibling", "sibling-run")!.IsLive);
    }

    [Theory]
    [InlineData("c")]
    [InlineData("child")]
    public async Task OpenOnlyRepairsSelectedOwnerAndProvenChildren(string selected)
    {
        await using var app = new DesktopRuntime(Seed());
        var store = app.Store;
        Assert.Equal(5, store.ReadGeneratingConversations().Count);
        await app.OpenAsync(selected, Token);
        Assert.Equal(selected != "c", store.FindRun("c", "r")!.IsLive);
        Assert.True(store.FindRun("unrelated", "unrelated-run")!.IsLive);
        foreach (var id in new[] { "child", "sibling" })
        {
            Assert.Equal(RunEndReason.ProcessRecovered, store.FindRun(id, id + "-run")!.EndReason);
            var row = store.ReadChatHeader(id)!;
            var payload = row.Payload.Element;
            Assert.Equal("failed", payload.GetProperty("subagentResultStatus").GetString());
            Assert.Equal("saved", payload.GetProperty("subagentResultJson").GetString());
            Assert.Equal("old", payload.GetProperty("subagentResultId").GetString());
            Assert.Equal("receipt", payload.GetProperty("subagentDeliveredResultId").GetString());
            await app.OpenAsync(selected, Token);
            Assert.Equal(row, store.ReadChatHeader(id));
        }
    }

    [Fact]
    public async Task CancellationAndReservationLeaveOwnedRowsAlone()
    {
        await using var app = new DesktopRuntime(Seed());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.OpenAsync("c", new CancellationToken(true)));
        Assert.Equal(5, app.Store.ReadGeneratingConversations().Count);
        Assert.True(app.Host.AgentSlots!.Reserve("c", "child"));
        try
        {
            await app.OpenAsync("c", Token);
            Assert.True(app.Store.FindRun("child", "child-run")!.IsLive);
            Assert.False(app.Store.FindRun("sibling", "sibling-run")!.IsLive);
        }
        finally { app.Host.AgentSlots.Release("child"); }
        await app.OpenAsync("c", Token);
        Assert.False(app.Store.FindRun("child", "child-run")!.IsLive);
    }

    [Fact]
    public async Task OneChildFailureRollsBackOnlyThatChild()
    {
        var paths = Seed();
        await using var app = new DesktopRuntime(paths);
        using var db = SqliteStorageSchemaTests.Open(paths.Database);
        SqliteStorageSchemaTests.Sql(db, """
            CREATE TRIGGER fail_child BEFORE UPDATE OF payload ON conversations
            WHEN NEW.id='child' BEGIN SELECT RAISE(ABORT,'injected'); END
            """);
        await app.OpenAsync("c", Token);
        Assert.True(app.Store.FindRun("child", "child-run")!.IsLive);
        Assert.False(app.Store.FindRun("sibling", "sibling-run")!.IsLive);
        await Assert.ThrowsAsync<SqliteException>(() => app.OpenAsync("child", Token));
    }

    [Fact]
    public async Task CacheRepairNeedsOrderingAndSkipsSyntheticResult()
    {
        var paths = Seed();
        using (var db = SqliteStorageSchemaTests.Open(paths.Database))
            SqliteStorageSchemaTests.Sql(db, """
                UPDATE runs SET active_slot=NULL, status=3, ended_at=10, end_reason=1 WHERE conversation_id IN ('cached','sibling');
                UPDATE messages SET status=5 WHERE conversation_id IN ('cached','sibling');
                UPDATE conversations SET payload=json_remove(payload,'$.subagentResultId') WHERE id='sibling';
                """);
        await using var app = new DesktopRuntime(paths);
        await app.OpenAsync("c", Token);
        string? State(string id) => app.Store.ReadChatHeader(id)!.Payload.Element.GetProperty("subagentResultStatus").GetString();
        Assert.Equal("completed", State("cached"));
        Assert.Equal("stopped", State("sibling"));
    }
}
