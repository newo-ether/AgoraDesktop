using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OllamaRuntimeTests
{
    [Fact]
    public async Task BlankWindowsLinesDoNotBecomeInvalidJsonEvents()
    {
        var input = "\r\n{\"done\":false}\r\n \t\r\n{\"done\":true}\r\n\r";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input));
        var events = new List<string>();
        await foreach (var item in JsonLines.ReadAsync(stream, TestContext.Current.CancellationToken))
            events.Add(item.Data);
        Assert.Equal(["{\"done\":false}", "{\"done\":true}"], events);
    }

    [Fact]
    public async Task ActualJsonLinesToolRoundUsesObjectArgumentsAndOrderedNamedResults()
    {
        int count = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token, contentType: "application/x-ndjson");
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref count) == 1 ? ToolResponse() : AnswerResponse(), token, 1);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "synthetic-remote-model", options:
            new JsonObjectPayload("{\"temperature\":0.4,\"top_p\":0.9,\"max_tokens\":128,\"think\":false}"), protocol: ProviderProtocol.Ollama);
        var run = await runtime.SendAsync("c", "question", config, token: TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.False(first.RootElement.GetProperty("think").GetBoolean());
        Assert.Equal(128, first.RootElement.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.False(first.RootElement.TryGetProperty("max_tokens", out _));
        var messages = second.RootElement.GetProperty("messages");
        Assert.Equal(JsonValueKind.Object, messages[1].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").ValueKind);
        Assert.Equal("create_memory_file", messages[2].GetProperty("tool_name").GetString());
        Assert.False(messages[2].TryGetProperty("tool_call_id", out _));
        Assert.Contains("stored", runtime.Memories.Read("ollama.md"));
        var output = runtime.Store.ReadSnapshot("c")!.Messages.Single(row => row.Role == StoredMessageRole.Model && row.Payload.Element.GetProperty("text").GetString() == "ollama answer");
        Assert.Equal(12, output.Payload.Element.GetProperty("tokenCount").GetInt32());
        Assert.Equal("summary", output.Payload.Element.GetProperty("thoughts").GetString());
    }

    [Theory]
    [InlineData("{\"think\":false}", "gpt-oss:20b")]
    [InlineData("{\"think\":\"none\"}", "gpt-oss:20b")]
    [InlineData("{\"think\":\"high\"}", "ordinary")]
    [InlineData("{\"presence_penalty\":1}", "ordinary")]
    public void InvalidNativeControlsFailBeforeHttp(string options, string model) => Assert.Throws<ArgumentException>(() =>
        new OpenAiChatConfiguration(new Uri("http://127.0.0.1/synthetic"), model, options: new JsonObjectPayload(options), protocol: ProviderProtocol.Ollama));

    [Theory]
    [InlineData("eof")]
    [InlineData("cap")]
    [InlineData("error")]
    public void ToolsNeverExecuteWithoutSuccessfulDone(string ending)
    {
        var decoder = new OllamaStream();
        var events = new List<ProviderStreamEvent>();
        events.AddRange(decoder.Accept("{\"message\":{\"tool_calls\":[{\"function\":{\"name\":\"test\",\"arguments\":{}}}]},\"done\":false}"));
        events.AddRange(ending switch
        {
            "cap" => decoder.Accept("{\"done\":true,\"done_reason\":\"length\"}"),
            "error" => decoder.Accept("{\"error\":\"rejected\"}"),
            _ => []
        });
        events.AddRange(decoder.Complete());
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        Assert.Empty(events.OfType<ProviderStreamEvent.Completed>());
    }

    [Fact]
    public async Task StopCancelsActualJsonLinesReadAndPreservesPartialOutput()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token, contentType: "application/x-ndjson");
            await LoopbackProviderServer.WriteAsync(stream, "{\"message\":{\"content\":\"ollama partial\"},\"done\":false}\n", token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model", protocol: ProviderProtocol.Ollama), token: TestContext.Current.CancellationToken);
        while (runtime.Store.ReadSnapshot("c")?.Messages.Any(row => row.Payload.Json.Contains("ollama partial")) != true)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await runtime.Host.OpenConversation("c").StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Status);
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Status == StoredMessageStatus.Stopped && row.Payload.Json.Contains("ollama partial"));
    }

    private static string ToolResponse() => "{\"message\":{\"tool_calls\":[{\"function\":{\"name\":\"create_memory_file\",\"arguments\":{\"name\":\"ollama.md\",\"content\":\"stored\",\"description\":\"synthetic\"}}}]},\"done\":false}\n{\"done\":true,\"done_reason\":\"stop\"}\n";
    private static string AnswerResponse() => "{\"message\":{\"thinking\":\"summary\",\"content\":\"ollama answer\"},\"done\":false}\r\n{\"done\":true,\"done_reason\":\"stop\",\"prompt_eval_count\":9,\"eval_count\":3}";
}
