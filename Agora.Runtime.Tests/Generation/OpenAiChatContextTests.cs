using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiChatContextTests
{
    [Fact]
    public async Task SelectedAncestorChainExcludesSiblingsAndResolvesPromptForEveryDispatch()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "first"),
            Row("a", "u", StoredMessageRole.Model, "answer"),
            Row("sibling", "u", StoredMessageRole.Model, "not selected"),
            Row("next", "a", StoredMessageRole.User, "next"));
        var prompt = "one";
        var count = 0;
        var config = Configuration(systemPrompt: _ => { count++; return ValueTask.FromResult<string?>(prompt); });
        var first = await OpenAiChatContext.CompileAsync(graph, "next", config, TestContext.Current.CancellationToken);
        prompt = "two";
        var second = await OpenAiChatContext.CompileAsync(graph, "next", config, TestContext.Current.CancellationToken);
        var history = first.Payload.GetProperty("messages");
        Assert.Equal(new[] { "one", "first", "answer", "next" }, history.EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Equal("two", second.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(2, count);
        Assert.Equal(0.4, first.Payload.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public async Task NearestSuccessfulCompactWinsAndMarkerIsRequestOnly()
    {
        var compact = Row("compact_ok", "old", StoredMessageRole.Model, "summary");
        var graph = Graph(Row("old", null, StoredMessageRole.User, "must disappear"), compact,
            Row("after", "compact_ok", StoredMessageRole.Model, "after"),
            Row("compact_failed", "after", StoredMessageRole.Model, "wrong", StoredMessageStatus.Error),
            Row("input", "compact_failed", StoredMessageRole.User, "question"));
        var request = await OpenAiChatContext.CompileAsync(graph, "input", Configuration(), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "<context_summary>\nsummary\n</context_summary>", "after", "question" },
            request.Payload.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Equal("summary", compact.Payload.Element.GetProperty("text").GetString());
        var continueRequest = await OpenAiChatContext.CompileAsync(graph, "compact_ok", Configuration(), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "<context_summary>\nsummary\n</context_summary>", "Please continue." },
            continueRequest.Payload.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
    }

    [Fact]
    public async Task CompleteToolSideResultsAreIncludedExactlyOnceInCallOrder()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "question"),
            Tool("calls", "u", StoredMessageRole.Model, "{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"one\",\"toolName\":\"read\",\"toolArgs\":\"{}\"},{\"type\":\"tool\",\"toolCallId\":\"two\",\"toolName\":\"list\",\"toolArgs\":\"{}\"}]}"),
            Tool("r1", "calls", StoredMessageRole.User, "{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"one\",\"toolResult\":\"first\"}]}"),
            Tool("r2", "calls", StoredMessageRole.User, "{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"two\",\"toolResult\":\"second\"}]}"));
        var request = await OpenAiChatContext.CompileAsync(graph, "r2", Configuration(), TestContext.Current.CancellationToken);
        var history = request.Payload.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "tool", "tool" }, history.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("one", history[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("two", history[3].GetProperty("tool_call_id").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrCyclicParentFailsClosed(bool cycle)
    {
        var graph = Graph(Row("u", cycle ? "a" : "missing", StoredMessageRole.User, "input"),
            Row("a", "u", StoredMessageRole.Model, "answer"));
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAiChatContext.CompileAsync(graph, "a", Configuration(),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TerminalNoticePrecedesNextUserOutsideAnyTemplates()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "one"), Row("u2", "u", StoredMessageRole.User, "two"),
            new StoredMessage("a", "c", "u2", "r", 2, StoredMessageRole.Model, StoredMessageStatus.Error, 1,
                payload: new JsonObjectPayload("""{"text":"partial","segments":[{"type":"error","content":"first"},{"type":"error","content":"connection reset"}]}""")),
            Row("next", "a", StoredMessageRole.User, "continue"));
        var config = Configuration().WithPromptProjection(_ => ValueTask.FromResult(
            new CompiledPrompt(null, "<user>", "</user>", "<answer>", "</answer>")));
        var request = await OpenAiChatContext.CompileAsync(graph, "next", config, TestContext.Current.CancellationToken);
        var history = request.Payload.GetProperty("messages");
        Assert.Equal(new[] { "user", "user", "assistant", "user", "user" },
            history.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(new[] { "<user>one</user>", "<user>two</user>", "<answer>partial</answer>",
            "<generation_interrupted reason=\"error\">\n" + GenerationErrorText.Normalize("en", "connection reset") +
            "\n</generation_interrupted>", "<user>continue</user>" },
            history.EnumerateArray().Select(m => m.GetProperty("content").GetString()));
    }

    [Fact]
    public async Task TrailingLegacyErrorAndEmptyStopShareOnlyOneApiNotice()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "input"),
            Row("a", "u", StoredMessageRole.Model, " \n", StoredMessageStatus.Stopped),
            Row("b", "a", StoredMessageRole.Error, "unknown host", StoredMessageStatus.Error));
        var config = Configuration();
        config.ErrorLanguage = "zh";
        var result = await OpenAiChatContext.CompileAsync(graph, "b", config, TestContext.Current.CancellationToken);
        var history = result.Payload.GetProperty("messages");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal("user", history[1].GetProperty("role").GetString());
        Assert.Equal("<generation_interrupted reason=\"stopped\" />\n\n<generation_interrupted reason=\"error\">\n" +
            GenerationErrorText.Normalize("zh", "unknown host") + "\n</generation_interrupted>", history[1].GetProperty("content").GetString());
        Assert.Equal("unknown host", graph.Messages.Last().Payload.Element.GetProperty("text").GetString());
    }

    [Fact]
    public async Task IncompleteToolHistoryIsInertAndUnownedImagesBecomePlaceholders()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "input"),
            Tool("a", "u", StoredMessageRole.Model,
                "{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"call\",\"toolName\":\"read\",\"toolArgs\":\"{}\"}]}"));
        var projected = await OpenAiChatContext.CompileAsync(graph, "a", Configuration(), TestContext.Current.CancellationToken);
        var archive = projected.Payload.GetProperty("messages")[1];
        Assert.Equal("user", archive.GetProperty("role").GetString());
        Assert.Contains("Archived activity record 1 used the capability named read", archive.GetProperty("content").GetString());
        Assert.DoesNotContain("tool_calls", projected.Payload.GetRawText());
        var images = Graph(Tool("image", null, StoredMessageRole.User, "{\"text\":\"image\",\"images\":[\"private-file\"]}"));
        var request = await OpenAiChatContext.CompileAsync(images, "image", Configuration(), TestContext.Current.CancellationToken);
        var parts = request.Payload.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("image", parts[0].GetProperty("text").GetString());
        Assert.Equal("[Attachment unavailable]", parts[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task GenerationBuildsWireHistoryFromActualCommittedGraphAcrossTwoRuns()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"reply\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var generation = new OpenAiChatGeneration(store, new OpenAiChatClient(http));
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var session = host.OpenConversation("c");
        var first = await generation.SendAsync(session, ConversationExecutionAdmissionTests.Request(), config, TestContext.Current.CancellationToken);
        var firstResult = await first!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, firstResult.Status);
        Assert.True(firstResult.Persisted);
        Assert.Null(firstResult.Error);
        var parent = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        var second = await generation.SendAsync(session, new DirectSendRequest("c", new JsonObjectPayload("{\"text\":\"next\"}"),
            "model", parent.Id, parent.RunId), config, TestContext.Current.CancellationToken);
        var secondResult = await second!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, secondResult.Status);
        Assert.True(secondResult.Persisted);
        Assert.Null(secondResult.Error);
        await server.NextRequestAsync(TestContext.Current.CancellationToken);
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.Equal(new[] { "input", "reply", "next" }, wire.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("content").GetString()));
        Assert.Equal(2, server.RequestCount);
    }

    [Theory]
    [InlineData(StoredMessageStatus.Stopped)]
    [InlineData(StoredMessageStatus.Error)]
    public async Task InterruptedToolsRemainHistoricalTextWithoutInventedProtocolResults(StoredMessageStatus status)
    {
        var interrupted = new StoredMessage("a", "c", "u", "r", 1, StoredMessageRole.Model, status, 1,
            payload: new JsonObjectPayload("{\"text\":\"partial\",\"statusDetail\":\"complete failure detail\",\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"unfinished\",\"toolName\":\"read\",\"toolArgs\":\"{}\",\"toolState\":\"calling\"}]}"));
        var graph = Graph(Row("u", null, StoredMessageRole.User, "input"), interrupted,
            Row("next", "a", StoredMessageRole.User, "continue"));
        var request = await OpenAiChatContext.CompileAsync(graph, "next", Configuration(), TestContext.Current.CancellationToken);
        var history = request.Payload.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "user", "user", "user" }, history.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.DoesNotContain("tool_calls", request.Payload.GetRawText());
        Assert.Equal("partial", history[1].GetProperty("content").GetString());
        Assert.Contains("used the capability named read", history[2].GetProperty("content").GetString());
        Assert.Contains(GenerationErrorText.Normalize("en", "complete failure detail"), history[3].GetProperty("content").GetString());
        Assert.DoesNotContain("toolResult", request.Payload.GetRawText());
        Assert.Contains("unfinished", interrupted.Payload.Json);
        Assert.Equal(status, interrupted.Status);
    }

    [Fact]
    public async Task RetainedProjectionKeepsEveryMergedSourceAndExcludesUnselectedSiblings()
    {
        var graph = Graph(Row("u", null, StoredMessageRole.User, "one"), Row("u2", "u", StoredMessageRole.User, "two"),
            Row("a", "u2", StoredMessageRole.Model, "answer"), Row("a2", "a", StoredMessageRole.Model, "more"),
            Row("sibling", "u2", StoredMessageRole.Model, "unselected"), Row("next", "a2", StoredMessageRole.User, "continue"));
        var configuration = Configuration();
        var request = await OpenAiChatContext.CompileAsync(graph, "next", configuration, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "one", "two", "answer\n\nmore", "continue" },
            request.Payload.GetProperty("messages").EnumerateArray().Select(row => row.GetProperty("content").GetString()));
        var retained = await OpenAiChatContext.RetainedMessageIdsAsync(graph, "next", configuration,
            JsonSerializer.SerializeToElement(Array.Empty<object>()), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "a", "a2", "next", "u", "u2" }, retained.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("sibling", retained);
    }

    [Fact]
    public async Task ReasoningReplayIsOptInAndProvidesEmptyValuesWhenAbsent()
    {
        var answer = new StoredMessage("a", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.Success, 1,
            payload: new JsonObjectPayload("""{"text":"answer","thoughts":"previous reasoning"}"""));
        var graph = Graph(Row("u", null, StoredMessageRole.User, "first"), answer,
            Row("u2", "a", StoredMessageRole.User, "next"), Row("a2", "u2", StoredMessageRole.Model, "second"),
            Row("end", "a2", StoredMessageRole.User, "end"));
        var config = Configuration();
        var normal = await OpenAiChatContext.CompileAsync(graph, "end", config, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("previous reasoning", normal.Payload.GetRawText());
        config.ReplayReasoning = true;
        var replay = await OpenAiChatContext.CompileAsync(graph, "end", config, TestContext.Current.CancellationToken);
        var rows = replay.Payload.GetProperty("messages");
        Assert.Equal("previous reasoning", rows[1].GetProperty("reasoning_content").GetString());
        Assert.Equal("", rows[3].GetProperty("reasoning_content").GetString());
        Assert.False(rows[0].TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public async Task LiveToolRoundPricesExactlyLikeTheSettledRequest()
    {
        string result = "tool output " + new string('z', 600) + "\n\"quoted\"";
        var live = new DurableGraphSnapshot(new StoredConversation("c", "test", "model", 1, 1),
            [new StoredRun("r", "c", null, RunStatus.Active, 2, 1, 1)],
            [Row("u", null, StoredMessageRole.User, "question"),
             new StoredMessage("m", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.ToolCalling, 1,
                 payload: new JsonObjectPayload("""{"text":"working","segments":[{"type":"tool","toolCallId":"call","toolName":"read","toolRoundId":"tool_round"}]}""")),
             new StoredMessage("tool_round", "c", "m", "r", 2, StoredMessageRole.Model, StoredMessageStatus.Success, 2,
                 payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text = "", segments = new[] {
                     new { type = "tool", toolCallId = "call", toolName = "read", toolRoundId = "tool_round",
                         toolArgs = "{\"path\":\"a\"}", toolResult = result } } }))),
             new StoredMessage("result_call", "c", "tool_round", "r", 3, StoredMessageRole.User, StoredMessageStatus.Success, 3,
                 payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text = "", segments = new[] {
                     new { type = "tool", toolCallId = "call", toolName = "read", toolRoundId = "tool_round", toolResult = result } } })))],
            [], []);
        var configuration = Configuration();
        var inFlight = await OpenAiChatContext.CompileMessagesAsync(live, "result_call", configuration, TestContext.Current.CancellationToken, accountPendingTools: true);
        var settled = await OpenAiChatContext.CompileMessagesAsync(live, "result_call", configuration, TestContext.Current.CancellationToken, accountPendingTools: false);
        Assert.Equal(ContextTokenEstimate.CountRequest(JsonSerializer.SerializeToElement(new { messages = settled })),
            ContextTokenEstimate.CountRequest(JsonSerializer.SerializeToElement(new { messages = inFlight })));
        Assert.Equal(1, inFlight.ToJsonString().Split("tool output").Length - 1);
        var pending = new DurableGraphSnapshot(new StoredConversation("c", "test", "model", 1, 1),
            [new StoredRun("r", "c", null, RunStatus.Active, 1, 1, 1)],
            [Row("u", null, StoredMessageRole.User, "question"),
             new StoredMessage("m", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.ToolCalling, 2,
                 payload: new JsonObjectPayload("""{"text":"thinking","segments":[{"type":"tool","toolCallId":"call","toolName":"read","toolArgs":"{\"path\":\"a\"}"}]}"""))],
            [], []);
        var archived = await OpenAiChatContext.CompileMessagesAsync(pending, "m", configuration, TestContext.Current.CancellationToken, accountPendingTools: true);
        Assert.Contains("path", archived.ToJsonString());
    }

    private static OpenAiChatConfiguration Configuration(Func<CancellationToken, ValueTask<string?>>? systemPrompt = null) =>
        new(new Uri("http://127.0.0.1:1/chat"), "model", options: new JsonObjectPayload("{\"temperature\":0.4}"), systemPrompt: systemPrompt);
    private static DurableGraphSnapshot Graph(params StoredMessage[] messages) =>
        new(new StoredConversation("c", "test", "model", 1, 1), [], messages, [], []);
    private static StoredMessage Row(string id, string? parent, StoredMessageRole role, string text,
        StoredMessageStatus status = StoredMessageStatus.Success) =>
        new(id, "c", parent, "r", 0, role, status, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text })));
    private static StoredMessage Tool(string id, string? parent, StoredMessageRole role, string json) =>
        new(id, "c", parent, "r", 0, role, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(json));
}
