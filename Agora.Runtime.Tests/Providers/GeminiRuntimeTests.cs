using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class GeminiRuntimeTests
{
    [Theory]
    [InlineData("memory_create")]
    [InlineData("create_memory_file")]
    public async Task ActualFunctionRoundRetainsSignatureAndNativeRequestShapes(string toolName)
    {
        int count = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref count) == 1 ? ToolResponse(toolName) : AnswerResponse(), token, 1);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "gemini-3-synthetic", "synthetic-key",
            new JsonObjectPayload("{\"temperature\":0.4,\"max_tokens\":128,\"top_p\":0.9}"),
            _ => ValueTask.FromResult<string?>("system text"), protocol: ProviderProtocol.Gemini);
        var run = await runtime.SendAsync("c", "question", config, token: TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        var first = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        var second = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Equal("synthetic-key", first.Headers["x-goog-api-key"]);
        Assert.False(first.Headers.ContainsKey("Authorization"));
        using var initial = JsonDocument.Parse(first.Body);
        Assert.False(initial.RootElement.TryGetProperty("model", out _));
        Assert.False(initial.RootElement.TryGetProperty("stream", out _));
        Assert.Equal("system text", initial.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(128, initial.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        var declarations = initial.RootElement.GetProperty("tools")[0].GetProperty("function_declarations");
        var names = declarations.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Contains("memory_create", names);
        Assert.DoesNotContain("create_memory_file", names);
        using var continuation = JsonDocument.Parse(second.Body);
        var contents = continuation.RootElement.GetProperty("contents");
        Assert.Equal("opaque-gemini", contents[1].GetProperty("parts")[0].GetProperty("thoughtSignature").GetString());
        Assert.Equal(toolName, contents[1].GetProperty("parts")[0].GetProperty("functionCall").GetProperty("name").GetString());
        Assert.Equal(toolName, contents[2].GetProperty("parts")[0].GetProperty("functionResponse").GetProperty("name").GetString());
        Assert.Contains("stored", runtime.Memories.Read("gemini.md"));
        var graph = runtime.Store.ReadSnapshot("c")!;
        var final = graph.Messages.Single(row => row.Role == StoredMessageRole.Model && row.Payload.Element.GetProperty("text").GetString() == "gemini answer");
        Assert.Equal(15, final.Payload.Element.GetProperty("tokenCount").GetInt32());
        Assert.Equal(2, final.Payload.Element.GetProperty("reasoningTokenCount").GetInt32());
        var toolResult = graph.Messages.Single(row => row.Id.StartsWith("result_", StringComparison.Ordinal));
        var switched = await OpenAiChatContext.CompileAsync(graph, toolResult.Id,
            new OpenAiChatConfiguration(server.Endpoint, "gemini-3-another", protocol: ProviderProtocol.Gemini), TestContext.Current.CancellationToken);
        Assert.Contains("Archived activity record 1 used the capability named", switched.Payload.GetRawText());
        Assert.Contains("Its stored output data was", switched.Payload.GetRawText());
        Assert.DoesNotContain("opaque-gemini", switched.Payload.GetRawText());
        Assert.DoesNotContain("functionCall", switched.Payload.GetRawText());
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("cap")]
    [InlineData("blocked")]
    [InlineData("missing-code-result")]
    [InlineData("missing-signature")]
    public void NonSemanticOrIncompleteOutputCannotAuthorizeTools(string ending)
    {
        var decoder = new GeminiStream(requiresCallSignature: ending == "missing-signature");
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept(JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] {
            new { functionCall = new { id = "call", name = "test", args = new { } } } } } } } })));
        if (ending == "missing-code-result") events.AddRange(decoder.Accept("{\"candidates\":[{\"content\":{\"parts\":[{\"executableCode\":{\"language\":\"PYTHON\",\"code\":\"1+1\"}}]},\"finishReason\":\"STOP\"}]}"));
        else if (ending == "blocked") events.AddRange(decoder.Accept("{\"promptFeedback\":{\"blockReason\":\"SAFETY\"}}"));
        else if (ending != "eof") events.AddRange(decoder.Accept("{\"candidates\":[{\"finishReason\":\"" + (ending == "cap" ? "MAX_TOKENS" : "STOP") + "\"}]}"));
        events.AddRange(decoder.Complete());
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.Empty(events.OfType<ProviderStreamEvent.Completed>());
    }

    [Fact]
    public async Task StopCancelsActualGeminiReadAndRetainsPartialOutput()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"gemini partial\"}]}}]}\n\n", token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model", protocol: ProviderProtocol.Gemini), token: TestContext.Current.CancellationToken);
        while (runtime.Store.ReadSnapshot("c")?.Messages.Any(row => row.Payload.Json.Contains("gemini partial")) != true)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await runtime.Host.OpenConversation("c").StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Status);
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Status == StoredMessageStatus.Stopped && row.Payload.Json.Contains("gemini partial"));
    }

    [Fact]
    public void HostedCodeIsDisplayOnlyAndTypedPartsRemainReplayable()
    {
        var decoder = new GeminiStream();
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept("{\"candidates\":[{\"content\":{\"parts\":[{\"executableCode\":{\"language\":\"PYTHON\",\"code\":\"1+1\"}},{\"codeExecutionResult\":{\"outcome\":\"OUTCOME_OK\",\"output\":\"2\"}}]},\"finishReason\":\"STOP\"}]}"));
        events.AddRange(decoder.Complete());
        Assert.Equal(2, events.OfType<ProviderStreamEvent.HostedTool>().Count());
        Assert.Equal(2, events.OfType<ProviderStreamEvent.ProtocolItem>().Count());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.Single(events.OfType<ProviderStreamEvent.Completed>());
    }
    private static string ToolResponse(string toolName) => "data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"id\":\"call_memory\",\"name\":" + JsonSerializer.Serialize(toolName) + ",\"args\":{\"name\":\"gemini.md\",\"content\":\"stored\",\"description\":\"synthetic\"}},\"thoughtSignature\":\"opaque-gemini\"}]},\"finishReason\":\"STOP\"}]}\n\n";
    private static string AnswerResponse() => "data: {\"candidates\":[{\"content\":{\"parts\":[{\"thought\":true,\"text\":\"summary\"},{\"text\":\"gemini answer\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":10,\"candidatesTokenCount\":3,\"thoughtsTokenCount\":2,\"totalTokenCount\":15}}\n\n";
}
