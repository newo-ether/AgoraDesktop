using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiResponsesTests
{
    [Fact]
    public async Task ActualResponsesToolRoundReplaysOpaqueReasoningAndFreshToolResult()
    {
        var token = TestContext.Current.CancellationToken;
        int requests = 0;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            var body = Interlocked.Increment(ref requests) == 1 ? ToolResponse() : AnswerResponse();
            await LoopbackProviderServer.WriteAsync(stream, body, cancellation, 1);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "responses-model", responsesApi: true,
            options: new JsonObjectPayload("{\"temperature\":0.4,\"max_tokens\":100,\"prompt_cache_key\":\"synthetic-cache\",\"reasoning\":{\"summary\":\"auto\"}}"));
        var run = await runtime.SendAsync("c", "remember this", configuration, token: token);
        var result = await run!.Completion.WaitAsync(token);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.True(result.Persisted);
        Assert.Null(result.Error);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
        Assert.False(first.RootElement.TryGetProperty("messages", out _));
        Assert.Equal("remember this", first.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
        Assert.Equal(100, first.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal("synthetic-cache", first.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.Equal("function", first.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.False(first.RootElement.GetProperty("tools")[0].TryGetProperty("function", out _));
        var input = second.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Contains(input, item => item.TryGetProperty("encrypted_content", out var encrypted) && encrypted.GetString() == "opaque-synthetic");
        Assert.Single(input, item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call");
        Assert.Contains(input, item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output" && item.GetProperty("call_id").GetString() == "call_memory");
        Assert.Contains("stored", runtime.Memories.Read("test.md"));
        var graph = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(1, Assert.Single(graph.Runs).CurrentPass);
        var final = graph.Messages.Single(m => m.Role == StoredMessageRole.Model && m.Status == StoredMessageStatus.Success && m.Payload.Element.GetProperty("text").GetString() == "done");
        Assert.Equal("part one\n\npart two", final.Payload.Element.GetProperty("thoughts").GetString());
        Assert.Equal(13, final.Payload.Element.GetProperty("tokenCount").GetInt32());
        Assert.Equal("responses-model", graph.Conversation.ModelId);
        var switched = await OpenAiChatContext.CompileAsync(graph, final.Id,
            new OpenAiChatConfiguration(server.Endpoint, "another-model", responsesApi: true), token);
        Assert.DoesNotContain("opaque-synthetic", switched.Payload.GetRawText());
    }

    [Fact]
    public async Task OrdinaryResponsesHistoryRetainsOpaqueItemsOnlyForTheExactEndpointAndModel()
    {
        var reason = new { type = "reasoning", id = "reason_ordinary", summary = Array.Empty<object>(), encrypted_content = "opaque-ordinary" };
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                Wire("response.output_item.added", 0, new { output_index = 0, item = reason }) +
                Wire("response.output_item.done", 1, new { output_index = 0, item = reason }) +
                Wire("response.output_text.delta", 2, new { output_index = 1, delta = "ordinary answer" }) +
                Wire("response.completed", 3, new { response = new { status = "completed" } }), cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model", responsesApi: true);
        var run = await runtime.SendAsync("c", "question", config, token: TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Status);
        var graph = runtime.Store.ReadSnapshot("c")!;
        var answer = graph.Messages.Single(row => row.Role == StoredMessageRole.Model);
        var same = await OpenAiChatContext.CompileAsync(graph, answer.Id, config, TestContext.Current.CancellationToken);
        Assert.Contains("opaque-ordinary", same.Payload.GetRawText());
        var switched = await OpenAiChatContext.CompileAsync(graph, answer.Id,
            new OpenAiChatConfiguration(new Uri(server.Endpoint, "/other"), "model", responsesApi: true), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("opaque-ordinary", switched.Payload.GetRawText());
        Assert.Contains("ordinary answer", switched.Payload.GetRawText());
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("open-call")]
    [InlineData("failed")]
    [InlineData("sequence")]
    [InlineData("incomplete")]
    public void TerminalAndIdentityFailuresNeverAuthorizeTools(string scenario)
    {
        var decoder = new OpenAiResponsesStream();
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept(Event("response.output_text.delta", 0, new { delta = "partial" })));
        switch (scenario)
        {
            case "eof": events.AddRange(decoder.Complete()); break;
            case "open-call":
                events.AddRange(decoder.Accept(Event("response.output_item.added", 1,
                    new { output_index = 0, item = new { type = "function_call", id = "fc", call_id = "call", name = "test", arguments = "{" } })));
                events.AddRange(decoder.Accept(Event("response.completed", 2, new { response = new { status = "completed" } })));
                break;
            case "failed": events.AddRange(decoder.Accept(Event("response.failed", 1, new { response = new { status = "failed", error = new { message = "denied" } } }))); break;
            case "incomplete": events.AddRange(decoder.Accept(Event("response.incomplete", 1, new { response = new { status = "incomplete" } }))); break;
            case "sequence": events.AddRange(decoder.Accept(Event("response.output_text.delta", 0, new { delta = "duplicate" }))); break;
        }
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.Completed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.True(decoder.IsClosed);
    }

    [Fact]
    public void HostedSearchIsNeverExecutableToolBatch()
    {
        var decoder = new OpenAiResponsesStream();
        var item = new { id = "search", type = "web_search_call", status = "in_progress", action = new { query = "synthetic" } };
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept(Event("response.output_item.added", 0, new { output_index = 0, item })));
        events.AddRange(decoder.Accept(Event("response.output_item.done", 1, new { output_index = 0, item = new { id = "search", type = "web_search_call", status = "completed" } })));
        events.AddRange(decoder.Accept(Event("response.completed", 2, new { response = new { status = "completed" } })));
        Assert.Equal(2, events.OfType<ProviderStreamEvent.HostedTool>().Count());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.Single(events.OfType<ProviderStreamEvent.Completed>());
    }

    internal static string AnswerResponse() => Wire("response.reasoning_summary_text.delta", 0, new { output_index = 0, summary_index = 0, delta = "part one" }) +
        Wire("response.reasoning_summary_text.delta", 1, new { output_index = 0, summary_index = 1, delta = "part two" }) +
        Wire("response.output_text.delta", 2, new { output_index = 1, delta = "done" }) +
        Wire("response.completed", 3, new { response = new { status = "completed", usage = new { input_tokens = 10, output_tokens = 3, total_tokens = 13 } } });

    private static string ToolResponse()
    {
        var reason = new { type = "reasoning", id = "rs", summary = Array.Empty<object>(), encrypted_content = "opaque-synthetic" };
        var call = new { type = "function_call", id = "fc", call_id = "call_memory", name = "create_memory_file",
            arguments = "{\"name\":\"test.md\",\"content\":\"stored\",\"description\":\"synthetic\"}" };
        return Wire("response.output_item.added", 0, new { output_index = 0, item = reason }) +
            Wire("response.output_item.done", 1, new { output_index = 0, item = reason }) +
            Wire("response.output_item.added", 2, new { output_index = 1, item = new { type = "function_call", id = "fc", call_id = "call_memory", name = "create_memory_file", arguments = "" } }) +
            Wire("response.function_call_arguments.delta", 3, new { output_index = 1, item_id = "fc", delta = call.arguments }) +
            Wire("response.output_item.done", 4, new { output_index = 1, item = call }) +
            Wire("response.completed", 5, new { response = new { status = "completed" } });
    }
    private static string Wire(string type, int sequence, object data) => "data: " + Event(type, sequence, data) + "\n\n";
    private static string Event(string type, int sequence, object data)
    {
        var json = JsonSerializer.SerializeToNode(data)!.AsObject();
        json["type"] = type;
        json["sequence_number"] = sequence;
        return json.ToJsonString();
    }
}
