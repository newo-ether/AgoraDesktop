using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiChatExecutionTests
{
    [Fact]
    public async Task ActualHttpStreamIsCheckpointedAndReopensWithOrderedSegmentsAndUsage()
    {
        var checkpointed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                Chunk("{\"reasoning_content\":\"consider\"}") + Chunk("{\"content\":\"hello\"}"), token, 1);
            await release.Task.WaitAsync(token);
            await LoopbackProviderServer.WriteAsync(stream, Chunk("{\"content\":\" world\"}") +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}\n\n" +
                "data: [DONE]\n\n", token);
        });
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = new SqliteConversationStore(path))
        {
            await using var host = new RuntimeHost(store);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            var worker = new OpenAiChatWorker(new OpenAiChatClient(http));
            var session = host.OpenConversation("c");
            var writes = 0;
            session.BeforeCheckpointWrite = () => { if (Interlocked.Increment(ref writes) == 1) checkpointed.TrySetResult(); };
            var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(),
                context => worker.RunAsync(context, Request(server)), TestContext.Current.CancellationToken);
            try
            {
                await checkpointed.Task.WaitAsync(TestContext.Current.CancellationToken);
                var before = store.ReadSnapshot("c")!;
                Assert.Equal(RunStatus.Active, Assert.Single(before.Runs).Status);
                Assert.False(run!.Completion.IsCompleted);
            }
            finally { release.TrySetResult(); }
            var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(result.Persisted);
            Assert.Null(result.Error);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
            Assert.Equal(1, server.RequestCount);
            using var wire = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
            Assert.Equal("model", wire.RootElement.GetProperty("model").GetString());
        }
        using var reopened = new SqliteConversationStore(path);
        var model = reopened.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Assert.Equal(StoredMessageStatus.Success, model.Status);
        var payload = model.Payload.Element;
        Assert.Equal("hello world", payload.GetProperty("text").GetString());
        Assert.Equal("consider", payload.GetProperty("thoughts").GetString());
        Assert.Equal(new[] { "thought", "answer" }, payload.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("type").GetString()));
        Assert.Equal(10, payload.GetProperty("tokenCount").GetInt64());
    }

    [Fact]
    public async Task StopCancelsActualHttpReadAndRetainsDurablePartialAnswer()
    {
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Chunk("{\"content\":\"partial\"}"), token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
            disconnected.TrySetResult();
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var worker = new OpenAiChatWorker(new OpenAiChatClient(http));
        var session = host.OpenConversation("c");
        var writes = 0;
        session.BeforeCheckpointWrite = () => { if (Interlocked.Increment(ref writes) == 1) consumed.TrySetResult(); };
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(),
            context => worker.RunAsync(context, Request(server)), TestContext.Current.CancellationToken);
        await consumed.Task.WaitAsync(TestContext.Current.CancellationToken);
        var stopped = await session.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(stopped!.Persisted);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion).Status);
        await disconnected.Task.WaitAsync(TestContext.Current.CancellationToken);
        var model = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Assert.Equal("partial", model.Payload.Element.GetProperty("text").GetString());
        Assert.Equal(StoredMessageStatus.Stopped, model.Status);
    }

    [Theory]
    [InlineData("data: bad-json\n\n", "provider_protocol")]
    [InlineData("", "provider_protocol")]
    [InlineData("data: {\"error\":{\"message\":\"rejected\"}}\n\n", "provider_api")]
    public async Task WireFailureRetainsPartialContentAndPersistsFailureWithoutRetry(string ending, string code)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Chunk("{\"content\":\"partial\"}") + ending, token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var worker = new OpenAiChatWorker(new OpenAiChatClient(http));
        var run = await host.OpenConversation("c").SendAsync(ConversationExecutionAdmissionTests.Request(),
            context => worker.RunAsync(context, Request(server)), TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Null(result.Error);
        var model = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Assert.Equal(StoredMessageStatus.Error, model.Status);
        Assert.Equal("partial", model.Payload.Element.GetProperty("text").GetString());
        Assert.Equal(code, model.Payload.Element.GetProperty("errorCode").GetString());
        Assert.Equal("error", model.Payload.Element.GetProperty("segments").EnumerateArray().Last().GetProperty("type").GetString());
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task ThoughtTimingSettlesDurationAndDropsTheLiveAnchor()
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Chunk("{\"reasoning_content\":\"consider\"}"), token, 1);
            // Start the gap on consumption. Both chunks can otherwise be buffered before
            // the worker sees either, yielding a valid sub-millisecond generation.
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await Task.Delay(40, token);
            await LoopbackProviderServer.WriteAsync(stream, Chunk("{\"content\":\"hello\"}") +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}\n\n" +
                "data: [DONE]\n\n", token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var worker = new OpenAiChatWorker(new OpenAiChatClient(http));
        var session = host.OpenConversation("c");
        session.BeforeCheckpointWrite = () => observed.TrySetResult();
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(),
            context => worker.RunAsync(context, Request(server)), TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, result.Status);
        var payload = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model).Payload.Element;
        var thought = payload.GetProperty("segments").EnumerateArray().First();
        Assert.Equal("thought", thought.GetProperty("type").GetString());
        Assert.True(thought.GetProperty("durationMs").GetInt64() > 0);
        Assert.False(thought.TryGetProperty("durationSampledAtElapsedRealtimeMs", out _));
        Assert.True(payload.GetProperty("thoughtTimeMs").GetInt64() > 0);
        Assert.True(payload.GetProperty("generationDurationMs").GetInt64() > 0);
    }

    private static OpenAiChatRequest Request(LoopbackProviderServer server)
    {
        using var json = JsonDocument.Parse("{\"model\":\"model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"input\"}]}");
        return new OpenAiChatRequest(server.Endpoint, json.RootElement);
    }
    private static string Chunk(string delta) => "data: {\"choices\":[{\"delta\":" + delta + "}]}\n\n";
}
