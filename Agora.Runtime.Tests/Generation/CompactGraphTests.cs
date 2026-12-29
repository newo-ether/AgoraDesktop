using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CompactGraphTests
{
    [Fact]
    public async Task RecompactPreservesTargetPositionAndEverySuffixRowThenDeletionRestoresFullContext()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        foreach (var text in new[] { "old question", "recent question" })
            await (await runtime.SendAsync("c", text, config, token: token))!.Completion.WaitAsync(token);
        await (await runtime.CompactAsync("c", config, retainCount: 2, token: token))!.Completion.WaitAsync(token);
        await (await runtime.SendAsync("c", "suffix", config, token: token))!.Completion.WaitAsync(token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var old = Assert.Single(before.Messages, row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
        var run = await runtime.CompactAsync("c", new OpenAiChatConfiguration(server.Endpoint, "new-model"), retainCount: 2,
            token: token, expectedReplacement: old);
        var result = await run!.Completion.WaitAsync(token);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Completed, result.Status);
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.Count, after.Messages.Count);
        Assert.Equal(before.MessageSelections, after.MessageSelections);
        foreach (var row in before.Messages.Where(m => m.Id != old.Id)) Assert.Equal(row, after.Messages.Single(m => m.Id == row.Id));
        var replacement = after.Messages.Single(m => m.Id == old.Id);
        Assert.NotEqual(old.RunId, replacement.RunId);
        Assert.DoesNotContain(after.Runs, r => r.Id == old.RunId);
        Assert.Equal(old.ParentId, replacement.ParentId);
        Assert.Equal(old.Timestamp, replacement.Timestamp);
        Assert.Equal("model", after.Conversation.ModelId);
        Assert.Equal("new-model", replacement.ModelName);
        foreach (var child in after.Runs.Where(r => r.ParentRunId == replacement.RunId))
            Assert.Contains(before.Runs, r => r.Id == child.Id && r.ParentRunId == old.RunId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.CompactAsync("c", config, token: token, expectedReplacement: old));
        var unchanged = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(after.Runs, unchanged.Runs);
        Assert.Equal(after.Messages, unchanged.Messages);
        Assert.Equal(after.MessageSelections, unchanged.MessageSelections);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeleteCompactAsync("c", old.Id, token, old));
        Assert.Contains(replacement, runtime.Store.ReadSnapshot("c")!.Messages);
        Assert.True(await runtime.DeleteCompactAsync("c", old.Id, token, replacement));
        var deleted = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.Count - 1, deleted.Messages.Count);
        foreach (var row in before.Messages.Where(m => m.Id != old.Id))
        {
            var actual = deleted.Messages.Single(m => m.Id == row.Id);
            Assert.Equal(row.ParentId == old.Id ? old.ParentId : row.ParentId, actual.ParentId);
            Assert.Equal(row.Payload, actual.Payload);
            Assert.Equal(row.RunId, actual.RunId);
        }
        var request = await OpenAiChatContext.CompileAsync(deleted, DesktopRuntime.SelectedMessages(deleted)[^1].Id, config, token);
        Assert.Contains("old question", request.Payload.GetRawText());
        Assert.DoesNotContain("<context_summary>", request.Payload.GetRawText());
        Assert.False(await runtime.DeleteCompactAsync("c", old.Id, token));
        var staleRun = new StoredRun("stale-replacement", "c", replacement.RunId, RunStatus.Active, 0, 99, 99);
        var staleOutput = new StoredMessage(old.Id, "c", old.ParentId, staleRun.Id, 0,
            StoredMessageRole.Model, StoredMessageStatus.Sending, old.Timestamp, "model");
        Assert.Throws<InvalidOperationException>(() => runtime.Store.ReplaceOutputGraph(
            new RunEffectIdentity("c", 9, staleRun.Id, 0, "replace"), staleRun, staleOutput, old,
            before.MessageSelections, 99, true));
        Assert.Equal(deleted.Runs, runtime.Store.ReadSnapshot("c")!.Runs);
        Assert.Equal(deleted.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        using var reopened = new SqliteConversationStore(runtime.Paths.Database);
        Assert.Equal(deleted.Messages, reopened.ReadSnapshot("c")!.Messages);
    }

    [Fact]
    public async Task StaleOrNonCompactTargetRollsBackWithoutNewRun()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var session = runtime.Host.OpenConversation("c");
        var run = await session.SendAsync(new DirectSendRequest("c", new JsonObjectPayload("{\"text\":\"hello\"}"), "model",
            newConversation: new StoredConversation("c", "test", "model", 1, 1), conversationModelId: "model"),
            _ => Task.FromResult(new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, new JsonObjectPayload("{\"text\":\"answer\"}"))), token);
        await run!.Completion.WaitAsync(token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var row = before.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Assert.Throws<ArgumentException>(() => runtime.Store.DeleteCompact("c", row, 9));
        Assert.Equal(before.Runs, runtime.Store.ReadSnapshot("c")!.Runs);
        Assert.Equal(before.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
    }
}
