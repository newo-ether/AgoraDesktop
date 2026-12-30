using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CompactRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrStoppedCompactNeverBecomesContextBoundaryOrDrainsGuidance(bool stop)
    {
        var token = TestContext.Current.CancellationToken;
        bool compactMode = false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"<context_summary>partial</context_\"}}]}\n\n", cancellation);
            if (compactMode)
            {
                if (stop) { await LoopbackProviderServer.WaitForDisconnectAsync(stream, cancellation); return; }
                await release.Task.WaitAsync(cancellation);
                await LoopbackProviderServer.WriteAsync(stream, "data: {\"error\":{\"message\":\"synthetic failure\"}}\n\n", cancellation);
            }
            else await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original input", configuration, token: token))!.Completion.WaitAsync(token);
        await server.NextRequestAsync(token);
        compactMode = true;
        var run = await runtime.CompactAsync("c", configuration, retainCount: 2, token: token);
        await server.NextRequestAsync(token);
        Assert.Null(await runtime.CompactAsync("c", configuration, token: token));
        var session = runtime.Host.OpenConversation("c");
        var receipt = await runtime.SendOrQueueAsync("c", "pending after compact", configuration, token);
        Assert.True(receipt.Queued);
        if (stop) await session.StopAsync(token);
        else release.TrySetResult();
        var result = await run!.Completion.WaitAsync(token);
        Assert.Equal(stop ? RunStatus.Stopped : RunStatus.Failed, result.Status);
        var settled = Assert.Single(runtime.ReadRemoteSessions(token, ids: new HashSet<string> { "c" }));
        Assert.Equal(run.Identity.RunId, settled.Completed);
        Assert.True(settled.SilentCompletion);
        Assert.Equal(1, await session.PendingGuidanceCountAsync());
        var graph = runtime.Store.ReadSnapshot("c")!;
        var capsule = Assert.Single(graph.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        var pending = new RemoteCompactTarget(capsule, ChatPath.GraphRevision(graph),
            () => Assert.Fail("Pending guidance must reject a marker edit before its admission callback."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Compaction.DeleteRemoteAsync(pending, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.Compaction.RecompactRemoteAsync(pending, configuration, token));
        Assert.Equal(receipt.QueueId, Assert.Single(await session.ReadQueueAsync()).Id);
        Assert.Equal(graph.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        var raw = capsule.Payload.Element.GetProperty("text").GetString();
        Assert.DoesNotContain("<context_summary>", raw);
        Assert.DoesNotContain("</context_", raw);
        Assert.DoesNotContain("Recent messages", raw);
        if (!stop) Assert.Equal("", raw);
        var context = await OpenAiChatContext.CompileAsync(graph, capsule.Id, configuration, token);
        Assert.Contains("original input", context.Payload.GetRawText());
        Assert.DoesNotContain("pending after compact", context.Payload.GetRawText());
        var retained = await runtime.RetainedContextMessageIdsAsync("c", configuration, token);
        Assert.All(graph.Messages.Where(row => row.Id != capsule.Id), row => Assert.Contains(row.Id, retained));
        Assert.DoesNotContain(capsule.Id, retained);
    }

    [Fact]
    public void StreamingStripsOnlySummaryWrappersAndDefersRetentionUntilSuccess()
    {
        const string partial = "  <context_summary>\r\n    code  \r\n</context_s";
        Assert.Equal("    code  ", CompactHistory.CompactText(partial, false, "tail"));
        Assert.Equal("", CompactHistory.CompactText("<context_s", false, "tail"));
        Assert.Equal("  plain  ", CompactHistory.CompactText("  plain  ", false, "tail"));
        Assert.Equal("code\n\n--- Recent messages (verbatim) ---\n\ntail", CompactHistory.CompactText(partial + "ummary>  ", true, "tail"));
        Assert.Equal("", CompactHistory.CompactText("<context_summary></context_summary>", true, "tail"));
    }

    [Fact]
    public void RetentionLabelsMultipleCallsAndCountsImagesWithoutLeakingPaths()
    {
        static StoredMessage Row(string id, string json) => new(id, "c", "p", "r", 1,
            StoredMessageRole.Model, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(json));
        var calls = Row("tool_1", """{"segments":[{"type":"tool","toolName":"one","toolArgs":"{}"},{"type":"tool","toolName":" ","toolArgs":"args"}],"images":["private1","private2"]}""");
        Assert.Equal("[Assistant tool request: one]\n{}\n\n[Assistant tool request: unknown]\nargs\n[Attached images: 2]",
            CompactHistory.RetainedMessage(calls));
        Assert.Equal("[Tool result]\nlegacy", CompactHistory.RetainedMessage(Row("result_1", """{"text":"legacy"}""")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task ManualCompactWorksOnOneTurnEvenWhenEverythingIsRetained(int keep)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"reply\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.Equal(0, runtime.ReadContextOptions().RetainCount);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "short input", config, token: token))!.Completion.WaitAsync(token);
        await server.NextRequestAsync(token);
        Assert.Null(await runtime.CompactAsync("c", config, retainCount: 8, token: token, automatic: true));
        var run = await runtime.CompactAsync("c", config, retainCount: keep, token: token);
        Assert.NotNull(run);
        Assert.Equal(RunStatus.Completed, (await run.Completion.WaitAsync(token)).Status);
        Assert.Contains("short input", (await server.NextRequestAsync(token)).Body);
        var row = Assert.Single(runtime.Store.ReadSnapshot("c")!.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        Assert.Equal(keep > 0 ? "reply\n\n--- Recent messages (verbatim) ---\n\n[User]\nshort input\n\n[Assistant]\nreply" : "reply",
            row.Payload.Element.GetProperty("text").GetString());
    }

    [Fact]
    public async Task CompactUsesOrdinaryHttpAndLifecycleWithoutChangingOriginalRowsOrConversationModel()
    {
        int requests = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var text = JsonSerializer.Serialize(Interlocked.Increment(ref requests) <= 2 ? "ordinary answer" : "<context_summary>\nsummary\n</context_summary>");
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":" + text + "},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "ordinary-model");
        foreach (var input in new[] { "old question", "recent question" })
        {
            var run = await runtime.SendAsync("c", input, config, token: TestContext.Current.CancellationToken);
            await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
            await server.NextRequestAsync(TestContext.Current.CancellationToken);
        }
        var before = runtime.Store.ReadSnapshot("c")!;
        var compact = await runtime.CompactAsync("c", new OpenAiChatConfiguration(server.Endpoint, "compact-model"), retainCount: 2,
            token: TestContext.Current.CancellationToken);
        Assert.NotNull(compact);
        var result = await compact.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.Count + 1, after.Messages.Count);
        foreach (var row in before.Messages) Assert.Equal(row, after.Messages.Single(m => m.Id == row.Id));
        Assert.Equal("ordinary-model", after.Conversation.ModelId);
        var capsule = Assert.Single(after.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        Assert.Equal(StoredMessageStatus.Success, capsule.Status);
        Assert.Contains("recent question", capsule.Payload.Element.GetProperty("text").GetString());
        Assert.DoesNotContain("<context_summary>", capsule.Payload.Element.GetProperty("text").GetString());
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.Contains("recent question", wire.RootElement.GetRawText());
        Assert.Contains("old question", wire.RootElement.GetRawText());
        Assert.False(wire.RootElement.TryGetProperty("tools", out _));
        Assert.Equal("user", wire.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString());
        var next = await runtime.SendAsync("c", "continue", config, token: TestContext.Current.CancellationToken);
        await next!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        using var resumed = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        var history = resumed.RootElement.GetProperty("messages");
        Assert.StartsWith("<context_summary>", history[0].GetProperty("content").GetString());
        Assert.DoesNotContain("old question", history.GetRawText());
        var retained = await runtime.RetainedContextMessageIdsAsync("c", config, TestContext.Current.CancellationToken);
        Assert.Contains(capsule.Id, retained);
        Assert.All(before.Messages, row => Assert.DoesNotContain(row.Id, retained));
        Assert.All(runtime.Store.ReadSnapshot("c")!.Messages.Where(row => row.RunId == next.Identity.RunId),
            row => Assert.Contains(row.Id, retained));
    }
}
