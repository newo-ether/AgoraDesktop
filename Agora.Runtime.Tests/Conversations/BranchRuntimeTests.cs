using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class BranchRuntimeTests
{
    private const string Answer = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RegenerateAndEditCreateFreshBranchesAndSwitchingPreservesEveryRowAndRecency()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original", config, token: Token))!.Completion.WaitAsync(Token);
        var original = runtime.Store.ReadSnapshot("c")!;
        var source = DesktopRuntime.SelectedMessages(original).Last();
        await (await runtime.Branches.RegenerateAsync("c", source, config, Token))!.Completion.WaitAsync(Token);
        var regenerated = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(2, regenerated.Runs.Count);
        Assert.Equal(3, regenerated.Messages.Count);
        foreach (var row in original.Messages) Assert.Equal(row, regenerated.Messages.Single(value => value.Id == row.Id));
        var replacement = DesktopRuntime.SelectedMessages(regenerated).Last();
        Assert.NotEqual(source.RunId, replacement.RunId);
        Assert.Equal(source.ParentId, replacement.ParentId);
        Assert.Equal(2, ChatPath.MessageBranches(regenerated, replacement).Count);
        long recency = regenerated.Conversation.LastUpdated;
        Assert.True(await runtime.Branches.SelectAsync("c", replacement, source.Id, regenerated.MessageSelections, Token));
        var switched = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(recency, switched.Conversation.LastUpdated);
        Assert.Equal(source.Id, DesktopRuntime.SelectedMessages(switched).Last().Id);
        Assert.Equal(regenerated.Messages, switched.Messages);
        Assert.Equal(regenerated.Runs, switched.Runs);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Branches.SelectAsync("c", replacement, source.Id, regenerated.MessageSelections, Token));
        var user = original.Messages.Single(row => row.Role == StoredMessageRole.User);
        await (await runtime.Branches.EditAsync("c", user, "edited", config, Token))!.Completion.WaitAsync(Token);
        var edited = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(3, edited.Runs.Count);
        Assert.Equal(5, edited.Messages.Count);
        foreach (var row in regenerated.Messages) Assert.Equal(row, edited.Messages.Single(value => value.Id == row.Id));
        Assert.Equal("edited", DesktopRuntime.SelectedMessages(edited)[0].Payload.Element.GetProperty("text").GetString());
        Assert.Equal(2, ChatPath.MessageBranches(edited, user).Count);
        using var reopened = new SqliteConversationStore(paths.Database);
        Assert.Equal(edited.MessageSelections, reopened.ReadSnapshot("c")!.MessageSelections);
        Assert.Equal(3, server.RequestCount);
    }

    [Fact]
    public async Task BranchDeletionRemovesOnlyStructuralSubtreeAndRepairsSelections()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original", config, token: Token))!.Completion.WaitAsync(Token);
        var source = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot("c")!).Last();
        await (await runtime.Branches.RegenerateAsync("c", source, config, Token))!.Completion.WaitAsync(Token);
        await (await runtime.SendAsync("c", "descendant", config, token: Token))!.Completion.WaitAsync(Token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var regeneration = before.Messages.Single(row => row.ParentId == source.ParentId && row.Id != source.Id);
        Assert.True(await runtime.Branches.DeleteAsync("c", regeneration, before.MessageSelections, Token));
        var deleted = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(2, deleted.Messages.Count);
        Assert.Single(deleted.Runs);
        Assert.Contains(source, deleted.Messages);
        Assert.Equal(source.Id, DesktopRuntime.SelectedMessages(deleted).Last().Id);
        Assert.False(await runtime.Branches.DeleteAsync("c", regeneration, deleted.MessageSelections, Token));
        var user = deleted.Messages.Single(row => row.Role == StoredMessageRole.User);
        Assert.True(await runtime.Branches.DeleteAsync("c", user, deleted.MessageSelections, Token));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Empty(runtime.Store.ReadConversations());
    }

    [Fact]
    public async Task ToolRoundUsesGenerationRootForBranchSelectionAndDeletion()
    {
        int pass = 0;
        var tool = "data: " + System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new {
            delta = new { tool_calls = new[] { new { index = 0, id = "branch-call", function = new {
                name = "memory_create", arguments = "{\"name\":\"branch.md\",\"content\":\"saved\"}" } } } },
            finish_reason = "tool_calls" } } }) + "\n\ndata: [DONE]\n\n";
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref pass) == 1 ? tool : Answer, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original", config, token: Token))!.Completion.WaitAsync(Token);
        var original = runtime.Store.ReadSnapshot("c")!;
        var terminal = DesktopRuntime.SelectedMessages(original).Last();
        var anchor = ChatPath.MessageActionAnchor(original, terminal)!;
        Assert.Equal(terminal.Id, anchor.Id);
        Assert.Contains("branch-call", anchor.Payload.Json);
        Assert.Single(original.Messages, row => row.Id.StartsWith("tool_", StringComparison.Ordinal) && row.ParentId == anchor.Id);
        Assert.Single(original.Messages, row => row.Id.StartsWith("result_", StringComparison.Ordinal));
        var toolRow = original.Messages.Single(row => row.Id.StartsWith("tool_", StringComparison.Ordinal));
        Assert.Null(ChatPath.MessageActionAnchor(original, toolRow));
        await (await runtime.Branches.RegenerateAsync("c", terminal, config, Token))!.Completion.WaitAsync(Token);
        var regenerated = runtime.Store.ReadSnapshot("c")!;
        var next = DesktopRuntime.SelectedMessages(regenerated).Last();
        Assert.Equal(anchor.ParentId, next.ParentId);
        Assert.Equal(2, ChatPath.MessageBranches(regenerated, next).Count);
        Assert.True(await runtime.Branches.SelectAsync("c", next, anchor.Id, regenerated.MessageSelections, Token));
        var switched = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(terminal.Id, DesktopRuntime.SelectedMessages(switched).Last().Id);
        Assert.True(await runtime.Branches.DeleteAsync("c", anchor, switched.MessageSelections, Token));
        var deleted = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(2, deleted.Messages.Count);
        Assert.Equal(next.Id, DesktopRuntime.SelectedMessages(deleted).Last().Id);
        Assert.Equal(original.Messages.Single(row => row.Role == StoredMessageRole.User && row.ParentId is null),
            deleted.Messages.Single(row => row.ParentId is null));
        Assert.Equal(2, deleted.Runs.Count);
        Assert.Equal(3, server.RequestCount);
    }

    [Fact]
    public async Task RootDeletionRetainsSiblingRootAndLastRootDeletionRollsBackOnFailure()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original", config, token: Token))!.Completion.WaitAsync(Token);
        var original = runtime.Store.ReadSnapshot("c")!;
        var root = original.Messages.Single(row => row.ParentId is null);
        Assert.True(ChatPath.BranchDeletesConversation(original, root.Id));
        await (await runtime.Branches.EditAsync("c", root, "sibling", config, Token))!.Completion.WaitAsync(Token);
        var branched = runtime.Store.ReadSnapshot("c")!;
        var sibling = branched.Messages.Single(row => row.ParentId is null && row.Id != root.Id);
        Assert.False(ChatPath.BranchDeletesConversation(branched, sibling.Id));
        Assert.True(await runtime.Branches.DeleteAsync("c", sibling, branched.MessageSelections, Token));
        var retained = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(original.Messages, retained.Messages);
        Assert.True(ChatPath.BranchDeletesConversation(retained, root.Id));
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER block_root_delete BEFORE DELETE ON conversations WHEN OLD.id='c' BEGIN SELECT RAISE(ABORT,'injected'); END");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => runtime.Branches.DeleteAsync("c", root, retained.MessageSelections, Token));
        var failed = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(retained.Conversation, failed.Conversation);
        Assert.Equal(retained.Messages, failed.Messages);
        Assert.Equal(retained.Runs, failed.Runs);
        Assert.Equal(retained.MessageSelections, failed.MessageSelections);
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER block_root_delete");
        Assert.True(await runtime.Branches.DeleteAsync("c", root, retained.MessageSelections, Token));
        using var reopened = new SqliteConversationStore(paths.Database);
        Assert.Null(reopened.ReadSnapshot("c"));
    }

    [Fact]
    public async Task ActiveLoopRejectsWholeGraphDeletionWithoutChangingIt()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        runtime.RegisterAutomationProvider(config);
        await (await runtime.SendAsync("c", "seed", config, token: Token))!.Completion.WaitAsync(Token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var root = before.Messages.Single(row => row.ParentId is null);
        runtime.StartLoop("c", 604800, 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Branches.DeleteAsync("c", root, before.MessageSelections, Token));
        Assert.Equal(before.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        Assert.Equal(before.Conversation, runtime.Store.ReadSnapshot("c")!.Conversation);
        runtime.StopLoop("c");
        Assert.True(await runtime.Branches.DeleteAsync("c", root, before.MessageSelections, Token));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
    }

    [Fact]
    public async Task BusyAndForeignTargetsFailWithoutMutatingBranches()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await release.Task.WaitAsync(token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var run = await runtime.SendAsync("c", "original", config, token: Token);
        await server.NextRequestAsync(Token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var user = before.Messages.Single(row => row.Role == StoredMessageRole.User);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Branches.EditAsync("c", user, "wrong", config, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Branches.DeleteAsync("c", user, before.MessageSelections, Token));
        Assert.Equal(before.MessageSelections, runtime.Store.ReadSnapshot("c")!.MessageSelections);
        release.TrySetResult(); await run!.Completion.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Branches.DeleteAsync("other", user, [], Token));
    }
}
