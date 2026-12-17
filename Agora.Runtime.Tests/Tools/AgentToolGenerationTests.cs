using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AgentToolGenerationTests
{
    [Fact]
    public async Task TwoToolResultsCommitBeforeSecondHttpPassAndFinalizationReopensAtPassOne()
    {
        int requests = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            var pass = Interlocked.Increment(ref requests);
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, pass == 1 ? ToolResponse() : AnswerResponse(), token);
        });
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = new SqliteConversationStore(path))
        {
            await using var host = new RuntimeHost(store);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            var session = host.OpenConversation("c");
            int executions = 0;
            var tools = new AgentToolRegistry([new AgentTool("echo", "Echo synthetic input", new JsonObjectPayload("{\"type\":\"object\"}"),
                (args, token) => { Interlocked.Increment(ref executions); return Task.FromResult(new AgentToolResult(args.GetProperty("value").GetString()!)); })]);
            var generation = new OpenAiChatGeneration(store, new OpenAiChatClient(http));
            var run = await generation.SendAsync(session, ConversationExecutionAdmissionTests.Request(),
                new OpenAiChatConfiguration(server.Endpoint, "model"), TestContext.Current.CancellationToken, tools);
            var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(result.Persisted);
            Assert.Null(result.Error);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
            Assert.Equal(2, executions);
            await server.NextRequestAsync(TestContext.Current.CancellationToken);
            using var second = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
            var history = second.RootElement.GetProperty("messages");
            Assert.Equal(new[] { "user", "assistant", "tool", "tool" }, history.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
            Assert.Equal("one", history[2].GetProperty("content").GetString());
            Assert.Equal("two", history[3].GetProperty("content").GetString());
            var graph = store.ReadSnapshot("c")!;
            Assert.Equal(5, graph.Messages.Count);
            Assert.Equal(1, Assert.Single(graph.Runs).CurrentPass);
            Assert.All(graph.Messages.Where(m => m.Role == StoredMessageRole.Model), m => Assert.Equal(StoredMessageStatus.Success, m.Status));
            Assert.Equal("final answer", DesktopRuntime.SelectedMessages(graph).Last().Payload.Element.GetProperty("text").GetString());
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.Equal(1, Assert.Single(reopened.ReadSnapshot("c")!.Runs).CurrentPass);
    }

    [Fact]
    public async Task StopInsideToolCancelsItWithoutContinuationOrInventedResults()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, ToolResponse(), token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tools = new AgentToolRegistry([new AgentTool("echo", "controlled", JsonObjectPayload.Empty, async (args, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new AgentToolResult("must not happen");
        })]);
        var run = await new OpenAiChatGeneration(store, new OpenAiChatClient(http)).SendAsync(session,
            ConversationExecutionAdmissionTests.Request(), new OpenAiChatConfiguration(server.Endpoint, "model"),
            TestContext.Current.CancellationToken, tools);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((await session.StopAsync(TestContext.Current.CancellationToken))!.Persisted);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion).Status);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
        var stopped = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        var next = await new OpenAiChatGeneration(store, new OpenAiChatClient(http)).SendAsync(session,
            new DirectSendRequest("c", new JsonObjectPayload("{\"text\":\"continue\"}"), "model", stopped.Id, stopped.RunId),
            new OpenAiChatConfiguration(server.Endpoint, "model"), TestContext.Current.CancellationToken);
        var resumed = await next!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(resumed.Persisted);
        Assert.Null(resumed.Error);
        Assert.Equal(2, server.RequestCount);
    }

    [Fact]
    public async Task ToolRoundStorageFailureRollsBackPassAndNeverStartsNextRequest()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(store);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, ToolResponse(), token);
        });
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var tools = new AgentToolRegistry([new AgentTool("echo", "fault", JsonObjectPayload.Empty, (args, token) =>
        {
            using var raw = SqliteStorageSchemaTests.Open(path);
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER IF NOT EXISTS fail_tool BEFORE INSERT ON messages WHEN NEW.run_sequence>1 BEGIN SELECT RAISE(ABORT,'injected'); END");
            return Task.FromResult(new AgentToolResult("value"));
        })]);
        var run = await new OpenAiChatGeneration(store, new OpenAiChatClient(http)).SendAsync(host.OpenConversation("c"),
            ConversationExecutionAdmissionTests.Request(), new OpenAiChatConfiguration(server.Endpoint, "model"),
            TestContext.Current.CancellationToken, tools);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Equal(1, server.RequestCount);
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(2, graph.Messages.Count);
        Assert.Equal(0, Assert.Single(graph.Runs).CurrentPass);
        using var cleanup = SqliteStorageSchemaTests.Open(path);
        SqliteStorageSchemaTests.Sql(cleanup, "DROP TRIGGER fail_tool");
    }

    [Fact]
    public async Task UnknownAndMalformedNamesNeverDispatchRegisteredTool()
    {
        int invoked = 0;
        var registry = new AgentToolRegistry([new AgentTool("echo", "test", JsonObjectPayload.Empty, (_, _) =>
            { invoked++; return Task.FromResult(new AgentToolResult("bad")); })]);
        using var metadata = JsonDocument.Parse("{}");
        foreach (var name in new[] { "unavailable", "agora_malformed_tool_call" })
            Assert.True((await registry.ExecuteAsync(new ProviderToolCall("k", "id", name, "{}", metadata.RootElement),
                TestContext.Current.CancellationToken)).IsError);
        Assert.Equal(0, invoked);
    }

    private static string ToolResponse() => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[" +
        "{\"index\":0,\"id\":\"call_one\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"value\\\":\\\"one\\\"}\"}}," +
        "{\"index\":1,\"id\":\"call_two\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"value\\\":\\\"two\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";
    private static string AnswerResponse() => "data: {\"choices\":[{\"delta\":{\"content\":\"final answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
}
