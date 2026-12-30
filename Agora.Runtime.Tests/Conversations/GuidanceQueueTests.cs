using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class GuidanceQueueTests
{
    private static JsonObjectPayload Input(string text) => new(JsonSerializer.Serialize(new { text }));
    private static ExecutionOutcome Answer() => new(RunStatus.Completed, RunEndReason.ModelCompleted, Input("answer"));
    private static DirectSendRequest Build(SqliteConversationStore store, JsonObjectPayload input)
    {
        var graph = store.ReadSnapshot("c");
        var parent = graph is null ? null : DesktopRuntime.SelectedMessages(graph).LastOrDefault();
        return new DirectSendRequest("c", input, "model", parent?.Id, parent?.RunId,
            graph is null ? new StoredConversation("c", "test", "model", 1, 1) : null, "model", expectedSelections: graph?.MessageSelections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyInputStaysInMemoryAndDrainsAsOneFreshRunAfterCompletionOrStop(bool stop)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendOrQueueAsync(Input("first"), input => Build(store, input), async context =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return Answer();
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var queued = new List<string>();
        foreach (var text in new[] { "one", "two" })
        {
            var receipt = await session.SendOrQueueAsync(Input(text), input => Build(store, input), _ =>
            {
                continued.TrySetResult();
                return Task.FromResult(Answer());
            }, TestContext.Current.CancellationToken);
            Assert.True(receipt.Queued);
            queued.Add(receipt.QueueId!);
            Assert.Null(receipt.Run);
        }
        Assert.Equal(2, await session.PendingGuidanceCountAsync());
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
        if (stop) await session.StopAsync(TestContext.Current.CancellationToken);
        else release.TrySetResult();
        Assert.True((await first.Run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Persisted);
        await continued.Task.WaitAsync(TestContext.Current.CancellationToken);
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(2, graph.Runs.Count);
        var rows = AssertBatch(graph, first.Run.Identity.RunId);
        Assert.Equal(queued, rows.Select(m => m.Id));
        Assert.Equal(0, await session.PendingGuidanceCountAsync());
    }

    private static StoredMessage[] AssertBatch(DurableGraphSnapshot graph, string initial)
    {
        var run = Assert.Single(graph.Runs, r => r.Id != initial);
        var rows = graph.Messages.Where(m => m.RunId == run.Id).OrderBy(m => m.RunSequence).ToArray();
        Assert.Equal(3, rows.Length);
        var inputs = rows[..2];
        Assert.All(inputs, row => Assert.Equal(StoredMessageRole.User, row.Role));
        Assert.Equal(new[] { "one", "two" }, inputs.Select(m => m.Payload.Element.GetProperty("text").GetString()));
        Assert.Equal(StoredMessageRole.Model, rows[2].Role);
        Assert.Equal(rows[0].Id, rows[1].ParentId);
        Assert.Equal(rows[1].Id, rows[2].ParentId);
        return inputs;
    }

    [Fact]
    public async Task FailedDurableClaimRequeuesExactlyBeforeNewerInputWithoutAutomaticReplay()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendOrQueueAsync(Input("first"), input => Build(store, input), async context =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return Answer();
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await session.SendOrQueueAsync(Input("one"), input => Build(store, input), _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeAdmissionCommit = () => { failed.TrySetResult(); throw new IOException("injected write failure"); };
        release.TrySetResult();
        await first.Run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        await failed.Task.WaitAsync(TestContext.Current.CancellationToken);
        while (await session.ReadStateAsync() is not RunState.Idle) await Task.Yield();
        Assert.Equal(1, await session.PendingGuidanceCountAsync());
        Assert.Single(store.ReadSnapshot("c")!.Runs);
        Assert.Null(await session.SendAsync(Build(store, Input("direct must not overtake")), _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken));
        session.BeforeAdmissionCommit = null;
        await session.SendOrQueueAsync(Input("two"), input => Build(store, input), _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken);
        while (store.ReadSnapshot("c")!.Runs.Count != 2) await Task.Yield();
        await host.DisposeAsync();
        AssertBatch(store.ReadSnapshot("c")!, first.Run.Identity.RunId);
    }

    [Fact]
    public async Task FailedDrainReturnsExactFrontBatchAndLaterExplicitSendCannotOvertakeIt()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendOrQueueAsync(Input("first"), input => Build(store, input), async context =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return Answer();
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        bool fail = true;
        var attempts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.SendOrQueueAsync(Input("one"), input =>
        {
            if (fail) { attempts.TrySetResult(); throw new IOException("injected build failure"); }
            return Build(store, input);
        }, _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken);
        release.TrySetResult();
        await first.Run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        await attempts.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await session.PendingGuidanceCountAsync());
        fail = false;
        await session.SendOrQueueAsync(Input("two"), input => Build(store, input), _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken);
        Assert.Equal(0, await session.PendingGuidanceCountAsync());
        await host.DisposeAsync();
        var graph = store.ReadSnapshot("c")!;
        AssertBatch(graph, first.Run.Identity.RunId);
    }

    [Fact]
    public async Task FailedSupersededPreparationCannotBlockOrReplayTwoIdenticalMessages()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var token = TestContext.Current.CancellationToken;
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnSettled = _ => settled.TrySetResult();
        int selectedLaunches = 0;
        var same = Input("same");
        var first = await session.SendOrQueuePreparedAsync(same,
            _ => throw new InvalidOperationException("Superseded configuration used."),
            _ => throw new InvalidOperationException("Superseded worker launched."),
            async () =>
            {
                preparing.TrySetResult();
                await release.Task.WaitAsync(token);
                throw new IOException("Stale preparation failed.");
            }, token);
        SendReceipt last;
        try
        {
            await preparing.Task.WaitAsync(token);
            last = await session.SendOrQueueAsync(same, value => Build(store, value), _ =>
            {
                Interlocked.Increment(ref selectedLaunches);
                return Task.FromResult(Answer());
            }, token);
            Assert.Equal(last.QueueId, Assert.Single(await session.ReadManualQueueAsync()).Id);
            Assert.Null(await session.StopExpectedAsync("obsolete", token));
            Assert.Equal(2, await session.PendingGuidanceCountAsync());
        }
        finally { release.TrySetResult(); }
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Null(session.PendingGuidanceError);
        Assert.Equal(1, selectedLaunches);
        Assert.Empty(await session.ReadQueueAsync());
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(RunStatus.Completed, Assert.Single(graph.Runs).Status);
        var users = graph.Messages.Where(m => m.Role == StoredMessageRole.User).OrderBy(m => m.RunSequence);
        Assert.NotEqual(first.QueueId, last.QueueId);
        Assert.Equal(new[] { first.QueueId, last.QueueId }, users.Select(m => m.Id));
    }

    [Fact]
    public async Task SourcedGuidanceKeepsItsOwnBubbleInsteadOfMerging()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendOrQueueAsync(Input("first"), input => Build(store, input), async context =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return Answer();
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((await session.SendOrQueueAsync(Input("typed"), input => Build(store, input),
            _ => Task.FromResult(Answer()), TestContext.Current.CancellationToken)).Queued);
        var answer = new JsonObjectPayload(new JsonObject
        {
            ["text"] = "pick\nchosen",
            ["source"] = MessageSource.Encode(MessageSource.AskUserAnswers([new MessageSourceAskUser("pick", "chosen")]))!
        }.ToJsonString());
        Assert.True((await session.SendOrQueueAsync(answer, input => Build(store, input), _ =>
            { continued.TrySetResult(); return Task.FromResult(Answer()); },
            TestContext.Current.CancellationToken)).Queued);
        release.TrySetResult();
        await continued.Task.WaitAsync(TestContext.Current.CancellationToken);
        await host.DisposeAsync();
        var users = store.ReadSnapshot("c")!.Messages
            .Where(m => m.Role == StoredMessageRole.User && m.RunId != first.Run!.Identity.RunId)
            .OrderBy(m => m.RunSequence).ToArray();
        Assert.Equal(new[] { "typed", "pick\nchosen" }, users.Select(m => m.Payload.Element.GetProperty("text").GetString()));
        Assert.False(users[0].Payload.Element.TryGetProperty("source", out _));
        var source = MessageSource.Decode(users[1].Payload.Element.GetProperty("source").GetString());
        Assert.Equal(MessageSource.AskUserKind, source!.Kind);
        Assert.Equal("chosen", Assert.Single(source.AskUser!).Answer);
    }
}
