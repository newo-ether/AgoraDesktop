using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AnthropicRuntimeTests
{
    [Fact]
    public async Task ActualToolRoundReplaysSignedThinkingOnlyForExactEndpointAndModel()
    {
        int requests = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref requests) == 1 ? ToolResponse() : AnswerResponse(), token, 1);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "claude-synthetic", "synthetic-key",
            new JsonObjectPayload("{\"max_tokens\":4096,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":1024}}"),
            _ => ValueTask.FromResult<string?>("system text"), protocol: ProviderProtocol.Anthropic);
        var run = await runtime.SendAsync("c", "question", config, token: TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        var first = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        var second = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Equal("synthetic-key", first.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", first.Headers["anthropic-version"]);
        Assert.False(first.Headers.ContainsKey("Authorization"));
        using var firstBody = JsonDocument.Parse(first.Body);
        Assert.Equal("system text", firstBody.RootElement.GetProperty("system").GetString());
        Assert.True(firstBody.RootElement.GetProperty("tools")[0].TryGetProperty("input_schema", out _));
        using var secondBody = JsonDocument.Parse(second.Body);
        var messages = secondBody.RootElement.GetProperty("messages");
        Assert.Equal("opaque-signature", messages[1].GetProperty("content")[0].GetProperty("signature").GetString());
        Assert.Equal("tool_use", messages[1].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("tool_result", messages[2].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Contains("stored", runtime.Memories.Read("anthropic.md"));
        var graph = runtime.Store.ReadSnapshot("c")!;
        var final = graph.Messages.Single(row => row.Role == StoredMessageRole.Model && row.Payload.Element.GetProperty("text").GetString() == "anthropic answer");
        // Usage is the sum of both tool-round requests, matching RequestTokenUsageAccumulator.
        // AnthropicStream.kt folds cache_creation_input_tokens and cache_read_input_tokens into
        // prompt_tokens, so input sums 2 + (7 + 3 + 4).
        Assert.Equal(22, final.Payload.Element.GetProperty("tokenCount").GetInt32());
        Assert.Equal(16, final.Payload.Element.GetProperty("inputTokenCount").GetInt32());
        Assert.Equal(6, final.Payload.Element.GetProperty("outputTokenCount").GetInt32());
        Assert.Equal(4, final.Payload.Element.GetProperty("cachedInputTokenCount").GetInt32());
        var toolResult = graph.Messages.Single(row => row.Id.StartsWith("result_", StringComparison.Ordinal));
        var switched = await OpenAiChatContext.CompileAsync(graph, toolResult.Id,
            new OpenAiChatConfiguration(server.Endpoint, "another-model", options: config.Options, protocol: ProviderProtocol.Anthropic), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("opaque-signature", switched.Payload.GetRawText());
        Assert.Contains("Archived activity record 1 used the capability named", switched.Payload.GetRawText());
        Assert.Contains("Its stored output data was", switched.Payload.GetRawText());
        Assert.DoesNotContain("\"type\":\"tool_use\"", switched.Payload.GetRawText());
        Assert.Equal(1, Assert.Single(graph.Runs).CurrentPass);
    }

    [Fact]
    public async Task StopRetainsActualAnthropicPartialOutputWithoutToolReplay()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Wire(new { type = "content_block_start", index = 0,
                content_block = new { type = "text", text = "partial anthropic" } }), token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model", protocol: ProviderProtocol.Anthropic),
            token: TestContext.Current.CancellationToken);
        while (runtime.Store.ReadSnapshot("c")?.Messages.Any(row => row.Payload.Json.Contains("partial anthropic")) != true)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await runtime.Host.OpenConversation("c").StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Status);
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Status == StoredMessageStatus.Stopped && row.Payload.Json.Contains("partial anthropic"));
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData("{\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":512}}")]
    [InlineData("{\"thinking\":{\"type\":\"adaptive\",\"budget_tokens\":1024}}")]
    [InlineData("{\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":1024},\"top_p\":0.5}")]
    [InlineData("{\"presence_penalty\":1}")]
    public void IncompatibleControlsFailBeforeHttp(string options) => Assert.Throws<ArgumentException>(() =>
        new OpenAiChatConfiguration(new Uri("http://127.0.0.1/test"), "model", options: new JsonObjectPayload(options), protocol: ProviderProtocol.Anthropic));

    [Theory]
    [InlineData("eof")]
    [InlineData("open")]
    [InlineData("truncated")]
    [InlineData("malformed")]
    [InlineData("error")]
    public void TerminalFailuresCannotAuthorizeToolBatch(string ending)
    {
        var decoder = new AnthropicStream();
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"call\",\"name\":\"tool\",\"input\":{}}}"));
        if (ending != "open") events.AddRange(decoder.Accept("{\"type\":\"content_block_stop\",\"index\":0}"));
        events.AddRange(ending switch
        {
            "open" => decoder.Accept("{\"type\":\"message_stop\"}"),
            "truncated" => decoder.Accept("{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"max_tokens\"}}"),
            "malformed" => decoder.Accept("not json"),
            "error" => decoder.Accept("{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"overloaded\"}}"),
            _ => []
        });
        events.AddRange(decoder.Complete());
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.Empty(events.OfType<ProviderStreamEvent.Completed>());
    }

    [Fact]
    public void StopReasonWithoutMessageStopStillProvesCompletionAfterClosedBlocks()
    {
        var decoder = new AnthropicStream();
        decoder.Accept("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"answer\"}}");
        decoder.Accept("{\"type\":\"content_block_stop\",\"index\":0}");
        decoder.Accept("{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}");
        Assert.Single(decoder.Complete().OfType<ProviderStreamEvent.Completed>());
    }

    internal static string AnswerResponse() => Wire(new { type = "message_start", message = new { usage = new { input_tokens = 7, cache_read_input_tokens = 4, cache_creation_input_tokens = 3 } } }) +
        Wire(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }) +
        Wire(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "anthropic answer" } }) +
        Wire(new { type = "content_block_stop", index = 0 }) +
        Wire(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 3 } }) +
        Wire(new { type = "message_stop" });

    private static string ToolResponse() => Wire(new { type = "message_start", message = new { usage = new { input_tokens = 2 } } }) +
        Wire(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }) +
        Wire(new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "summary" } }) +
        Wire(new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "opaque-signature" } }) +
        Wire(new { type = "content_block_stop", index = 0 }) +
        Wire(new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = "call_memory", name = "memory_create", input = new { } } }) +
        Wire(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "{\"name\":\"anthropic.md\",\"content\":\"stored\",\"description\":\"synthetic\"}" } }) +
        Wire(new { type = "content_block_stop", index = 1 }) +
        Wire(new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { output_tokens = 3 } }) +
        Wire(new { type = "message_stop" });
    private static string Wire(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";
}
