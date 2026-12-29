using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ForkShareTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Answer = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    [Fact]
    public async Task ForkCopiesSelectedBranchWithFreshIdsAndCanContinueWithoutChangingSource()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Answer, token); });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "original", config, token:Token))!.Completion.WaitAsync(Token);
        var first = runtime.Store.ReadSnapshot("c")!;
        await (await runtime.Branches.RegenerateAsync("c", DesktopRuntime.SelectedMessages(first).Last(), config, Token))!.Completion.WaitAsync(Token);
        var source = runtime.Store.ReadSnapshot("c")!;
        var fork = await runtime.Branches.ForkAsync("c", token:Token);
        var graph = runtime.Store.ReadSnapshot(fork.Id)!;
        Assert.Equal(source.Conversation.Title, fork.Title);
        Assert.False(fork.HasUnreadGeneration);
        Assert.Equal(2, graph.Runs.Count);
        Assert.Equal(2, graph.Messages.Count);
        Assert.All(graph.Messages, row => Assert.DoesNotContain(source.Messages, old => old.Id == row.Id));
        Assert.Equal(new[] { "original", "answer" }, DesktopRuntime.SelectedMessages(graph).Select(Text));
        Assert.Equal(source.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        Assert.Equal(source.MessageSelections, runtime.Store.ReadSnapshot("c")!.MessageSelections);
        await (await runtime.SendAsync(fork.Id, "continue fork", config, token:Token))!.Completion.WaitAsync(Token);
        Assert.Equal(4, runtime.Store.ReadSnapshot(fork.Id)!.Messages.Count);
        Assert.Equal(source.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        Assert.Equal("# original\n\n## User\n\noriginal\n\n## Assistant\n\nanswer", runtime.ShareConversation("c"));
        Assert.Equal("# original\n\n## Assistant\n\nanswer", runtime.ShareConversation("c", DesktopRuntime.SelectedMessages(source).Last().Id));
    }
    [Fact]
    public async Task ToolResultHistorySurvivesForkButIsNotDisclosedByShare()
    {
        int pass = 0;
        string tool = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"fork-call\",\"function\":{\"name\":\"memory_create\",\"arguments\":\"{\\\"name\\\":\\\"fork.md\\\",\\\"content\\\":\\\"private tool content\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        { await LoopbackProviderServer.HeadersAsync(stream, token); await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref pass)==1?tool:Answer, token); });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "question", config, token:Token))!.Completion.WaitAsync(Token);
        var original = runtime.Store.ReadSnapshot("c")!;
        var fork = await runtime.Branches.ForkAsync("c", token:Token);
        var graph = runtime.Store.ReadSnapshot(fork.Id)!;
        Assert.Equal(original.Messages.Count, graph.Messages.Count);
        Assert.Contains(graph.Messages, row => row.Role==StoredMessageRole.User&&row.Payload.Json.Contains("toolResult"));
        Assert.Equal("# question\n\n## User\n\nquestion\n\n## Assistant\n\nanswer", runtime.ShareConversation(fork.Id));
        await (await runtime.SendAsync(fork.Id, "continue", config, token:Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        await server.NextRequestAsync(Token);
        Assert.Contains("tool_call_id", (await server.NextRequestAsync(Token)).Body);
        Assert.DoesNotContain("private tool content", runtime.ShareConversation(fork.Id));
    }
    [Fact]
    public async Task BusySourceRefusesForkAndShareWithoutCreatingConversation()
    {
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n", token);
            streaming.SetResult();
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run=await runtime.SendAsync("c","busy",new OpenAiChatConfiguration(server.Endpoint,"model"),token:Token);
        // Request receipt precedes the response writes. Stopping there races the fixture on Linux.
        await streaming.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runtime.Branches.ForkAsync("c",token:Token));
        Assert.Throws<InvalidOperationException>(()=>runtime.ShareConversation("c"));
        Assert.Single(runtime.Store.ReadConversations());
        await runtime.Host.OpenConversation("c").StopAsync(Token);
        await run!.Completion.WaitAsync(Token);
    }
    private static string Text(StoredMessage row)=>row.Payload.Element.GetProperty("text").GetString()!;
}
