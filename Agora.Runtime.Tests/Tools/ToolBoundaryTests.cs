using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ToolBoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Answer = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    private static string ToolReply => "data: " + JsonSerializer.Serialize(new { choices = new[] { new
    {
        delta = new { tool_calls = new[] { new { index = 0, id = "boundary-tool", function = new
            { name = "memory_create", arguments = JsonSerializer.Serialize(new { name = "boundary.md", content = "saved" }) } } } },
        finish_reason = "tool_calls"
    } } }) + "\n\ndata: [DONE]\n\n";

    [Fact]
    public async Task PreservedCompactAdvertisesLocalToolsButCannotExecuteThem()
    {
        var compacting = false;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, compacting ? ToolReply : Answer, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        Assert.Same(config, runtime.CompactConfiguration(config, "other:unconfigured", true));
        Assert.Throws<InvalidOperationException>(() => runtime.CompactConfiguration(config, "other:unconfigured", false));
        var original = await runtime.SendAsync("c", "input", config, token: Token);
        await original!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        compacting = true;
        var compact = await runtime.CompactAsync("c", config, 0, preserveSystemPrompt: true, token: Token);
        var result = await compact!.Completion.WaitAsync(Token);
        Assert.Contains("memory_create", (await server.NextRequestAsync(Token)).Body);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Empty(runtime.Memories.List());
        Assert.Equal(2, server.RequestCount);
    }

    [Theory]
    [InlineData("success", true, false)]
    [InlineData("success", true, true)]
    [InlineData("success", false, true)]
    [InlineData("failure", true, true)]
    [InlineData("stop", true, true)]
    [InlineData("launch", true, true)]
    public async Task ExactCompactSettlementControlsFifoAndNoInputContinuation(string outcome, bool queue, bool preserve)
    {
        int mode = 0;
        var toolReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compactReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compactRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var current = Volatile.Read(ref mode);
            if (current == 1)
            {
                toolReady.TrySetResult();
                await toolRelease.Task.WaitAsync(token);
                Interlocked.Exchange(ref mode, 2);
                await LoopbackProviderServer.WriteAsync(stream, ToolReply, token);
            }
            else if (current == 2)
            {
                compactReady.TrySetResult();
                if (outcome == "stop") { await LoopbackProviderServer.WaitForDisconnectAsync(stream, token); return; }
                await compactRelease.Task.WaitAsync(token);
                Interlocked.Exchange(ref mode, 3);
                await LoopbackProviderServer.WriteAsync(stream, outcome == "failure"
                    ? "data: {\"error\":{\"message\":\"compact rejected\"}}\n\n" : Answer, token);
            }
            else await LoopbackProviderServer.WriteAsync(stream, Answer, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        foreach (var text in new[] { "older input" + new string('x', 20000), "recent input" })
        {
            await (await runtime.SendAsync("c", text, config, token: Token))!.Completion.WaitAsync(Token);
            await server.NextRequestAsync(Token);
        }
        var session = runtime.Host.OpenConversation("c");
        mode = 1;
        var origin = await runtime.SendAsync("c", "tool origin", config, token: Token);
        await toolReady.Task.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        if (queue) Assert.True((await runtime.SendOrQueueAsync("c", "FIFO input", config, Token)).Queued);
        runtime.Settings.Update(root =>
        {
            root["contextCompactEnabled"] = true;
            root["contextCompactPreserveSystemPrompt"] = preserve;
            root["contextTokenBudget"] = 4096;
            root["contextCompactRetainCount"] = 2;
        });
        if (outcome == "launch") session.BeforeAdmissionCommit = () => throw new IOException("compact launch fault");
        toolRelease.TrySetResult();
        Assert.True((await origin!.Completion.WaitAsync(Token)).Persisted);
        if (outcome != "launch")
        {
            await compactReady.Task.WaitAsync(Token);
            var compactWire = (await server.NextRequestAsync(Token)).Body;
            Assert.DoesNotContain("FIFO input", compactWire);
            if (preserve) Assert.Contains("\"memory_create\"", compactWire);
            else Assert.DoesNotContain("\"tools\"", compactWire);
            if (queue) Assert.Equal(1, await session.PendingGuidanceCountAsync());
            if (outcome == "stop") await session.StopAsync(Token);
            else compactRelease.TrySetResult();
        }
        if (outcome == "success")
        {
            var continuation = (await server.NextRequestAsync(Token)).Body;
            Assert.Contains("context_summary", continuation);
            Assert.Equal(queue, continuation.Contains("FIFO input", StringComparison.Ordinal));
        }
        await UntilAsync(async () => await session.ReadStateAsync() is RunState.Idle &&
            (outcome != "success" || await session.PendingGuidanceCountAsync() == 0));
        var graph = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal("saved", runtime.Memories.Read("boundary.md"));
        Assert.Equal(outcome == "success" ? 0 : 1, await session.PendingGuidanceCountAsync());
        Assert.Equal(outcome == "launch" ? 3 : outcome == "success" ? 5 : 4, graph.Runs.Count);
        Assert.Equal(outcome == "success" && queue ? 1 : 0,
            graph.Messages.Count(row => row.Payload.Element.TryGetProperty("text", out var text) && text.GetString() == "FIFO input"));
        Assert.Equal(outcome == "success" ? 5 : outcome == "launch" ? 3 : 4, server.RequestCount);
    }

    [Fact]
    public async Task GuidanceAtToolBoundaryPrecedesAnotherProviderPassWithoutCompact()
    {
        int pass = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            if (Interlocked.Increment(ref pass) == 1)
            { await release.Task.WaitAsync(token); await LoopbackProviderServer.WriteAsync(stream, ToolReply, token); }
            else await LoopbackProviderServer.WriteAsync(stream, Answer, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var first = await runtime.SendAsync("c", "origin", config, token: Token);
        await server.NextRequestAsync(Token);
        Assert.True((await runtime.SendOrQueueAsync("c", "guidance before next pass", config, Token)).Queued);
        release.TrySetResult();
        await first!.Completion.WaitAsync(Token);
        var next = (await server.NextRequestAsync(Token)).Body;
        Assert.Contains("guidance before next pass", next);
        Assert.Contains("boundary-tool", next);
        await UntilAsync(async () => await runtime.Host.OpenConversation("c").ReadStateAsync() is RunState.Idle);
        Assert.Equal(2, runtime.Store.ReadSnapshot("c")!.Runs.Count);
        Assert.Equal(2, server.RequestCount);
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await predicate()) await Task.Delay(10, timeout.Token);
    }
}
