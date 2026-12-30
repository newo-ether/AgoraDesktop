using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderReplayTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InterruptedSecondPassReplaysOnlyTheProviderAndResetsTheDurableCheckpointBeforeWaiting()
    {
        int requests = 0, executions = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            var wire = Interlocked.Increment(ref requests) switch
            {
                1 => Event(new { tool_calls = new[] { Tool("first") } }, "tool_calls") + "data: [DONE]\n\n",
                2 => Event(new { reasoning_content = "discard thought" }) +
                     Event(new { content = "discard text" }) + Event(new { tool_calls = new[] { Tool("discard") } }) +
                     "data: malformed\n\n",
                _ => Event(new { content = "winner" }, "stop") + "data: [DONE]\n\n"
            };
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, wire, token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var tools = new AgentToolRegistry([new AgentTool("echo", "test", JsonObjectPayload.Empty, (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult(new AgentToolResult("committed"));
        })]);
        StoredMessage? waiting = null;
        var client = new OpenAiChatClient(http)
        {
            RetryWait = (_, _) =>
            {
                waiting = DesktopRuntime.SelectedMessages(store.ReadSnapshot("c")!).Last();
                return Task.CompletedTask;
            }
        };
        var run = await new OpenAiChatGeneration(store, client).SendAsync(session,
            ConversationExecutionAdmissionTests.Request(), new OpenAiChatConfiguration(server.Endpoint, "model"), Token, tools);
        var result = await run!.Completion.WaitAsync(Token);
        Assert.Null(result.Error);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(3, requests);
        Assert.Equal(1, executions);
        Assert.NotNull(waiting);
        Assert.Equal(1, waiting.Payload.Element.GetProperty("retryAttempt").GetInt32());
        Assert.Contains("first", waiting.Payload.Json);
        Assert.DoesNotContain("discard", waiting.Payload.Json);
        Assert.Equal(StoredMessageStatus.Sending, waiting.Status);
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(1, Assert.Single(graph.Runs).CurrentPass);
        var final = DesktopRuntime.SelectedMessages(graph).Last();
        Assert.Equal(waiting.Id, final.Id);
        Assert.DoesNotContain("discard", final.Payload.Json);
        Assert.False(final.Payload.Element.TryGetProperty("errorCode", out _));
        Assert.Equal("winner", final.Payload.Element.GetProperty("text").GetString());
        await server.NextRequestAsync(Token);
        var second = await server.NextRequestAsync(Token);
        var third = await server.NextRequestAsync(Token);
        Assert.Contains("committed", third.Body);
        Assert.Equal(second.Body, third.Body);
    }

    [Fact]
    public void RollbackRestoresCommittedCountersAndDiscardsDetachedProtocolAndToolState()
    {
        var preceding = new ProviderTokenUsage(42, 40, OutputTokenCount: 2);
        var output = new ProviderOutputAccumulator(responseEndpoint: "endpoint", responseModel: "model",
            priorUsage: preceding, priorThoughtTimeMs: 19)
        {
            PriorSegments = new JsonArray(new JsonObject { ["type"] = "tool", ["toolRoundId"] = "committed" })
        };
        var stale = JsonSerializer.SerializeToElement(new { id = "discard", total_tokens = 999 });
        var call = new ProviderToolCall("same", "discard", "unused", "{}", stale);
        output.Accept(new ProviderStreamEvent.Metadata(stale));
        output.Accept(new ProviderStreamEvent.ThoughtDelta("discard"));
        output.Accept(new ProviderStreamEvent.ToolCallUpdate(call));
        output.Accept(new ProviderStreamEvent.ToolCallsReady([call]));
        output.Accept(new ProviderStreamEvent.HostedTool(stale));
        output.Accept(new ProviderStreamEvent.ProtocolItem(stale));
        output.Accept(new ProviderStreamEvent.Usage(stale));
        var old = output.Snapshot();
        output.Accept(new ProviderStreamEvent.Retrying(1, 5, TimeSpan.FromSeconds(5))
            { Failure = new(ProviderFailureKind.Protocol, "read failure") });
        Assert.False(output.HasTools);
        Assert.False(output.HasHostedOutput);
        Assert.Empty(output.ReadyTools);
        Assert.Equal(19, output.ThoughtTimeMs);
        Assert.Equal(preceding, output.AggregateUsage);
        var reset = CheckpointPayloadMerge.Merge(old.Json, output.Snapshot());
        Assert.DoesNotContain("discard", reset);
        Assert.Contains("committed", reset);
        Assert.Contains("read failure", reset);
        output.Accept(new ProviderStreamEvent.TextDelta("replacement"));
        var next = CheckpointPayloadMerge.Merge(reset, output.Snapshot());
        Assert.DoesNotContain("read failure", next);
        Assert.DoesNotContain("discard", next);
        Assert.Contains("replacement", next);
    }

    [Fact]
    public void RetryRemovesOptionalCountersWithoutDroppingOtherMessageProperties()
    {
        var output = new ProviderOutputAccumulator();
        output.Accept(new ProviderStreamEvent.Retrying(1, 5, TimeSpan.FromSeconds(5)));
        var merged = CheckpointPayloadMerge.Merge(
            """{"tokenCount":123,"thoughtTimeMs":23,"outputTokenCount":5,"unrelated":"keep"}""", output.Snapshot());
        Assert.Contains("keep", merged);
        Assert.Null(ProviderTokenUsage.FromPersisted(JsonSerializer.Deserialize<JsonElement>(merged)));
        Assert.DoesNotContain("thoughtTimeMs", merged);
    }

    [Fact]
    public async Task ExhaustedAttemptsPersistOnlyTheLastPartialTextAndOneError()
    {
        int requests = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            int attempt = Interlocked.Increment(ref requests);
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Event(new { content = $"attempt {attempt}" }) + "data: broken\n\n", token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        var run = await new OpenAiChatGeneration(store, client).SendAsync(host.OpenConversation("c"),
            ConversationExecutionAdmissionTests.Request(), new OpenAiChatConfiguration(server.Endpoint, "model"), Token);
        var result = await run!.Completion.WaitAsync(Token);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.True(result.Persisted);
        Assert.Equal(6, requests);
        var snapshot = DesktopRuntime.SelectedMessages(store.ReadSnapshot("c")!).Last().Payload.Element;
        Assert.Equal("attempt 6", snapshot.GetProperty("text").GetString());
        Assert.Equal(0, snapshot.GetProperty("retryAttempt").GetInt32());
        Assert.Single(snapshot.GetProperty("segments").EnumerateArray(), s => s.GetProperty("type").GetString() == "error");
    }

    [Theory]
    [InlineData(400, "timeout")]
    [InlineData(401, "failed_to_generate")]
    [InlineData(429, "insufficient_quota")]
    [InlineData(503, "invalid_api_key")]
    [InlineData(null, "The Provider output was truncated by its token limit.")]
    public void PermanentFailureDoesNotReplay(int? status, string message) =>
        Assert.False(ProviderRetryPolicy.CanRetry(new(ProviderFailureKind.Api, message, status), hasOutput: true));

    private static object Tool(string id) => new { index = 0, id, function = new { name = "echo", arguments = "{}" } };
    private static string Event(object delta, string? finish = null) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason = finish } } }) + "\n\n";
}
