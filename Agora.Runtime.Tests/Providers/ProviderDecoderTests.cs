using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderDecoderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FiveOverlappingRequestsKeepTheirOwnFramingTerminalsAndUsageOnOneClient()
    {
        using var http = new HttpClient();
        var receipts = new ConcurrentBag<(string Model, long Tokens)>();
        var client = new OpenAiChatClient(http)
        {
            RecordUsage = (model, usage) => receipts.Add((model, ProviderTokenUsage.FromOpenAiUsage(usage!.Value).TotalTokenCount))
        };
        var protocols = Enum.GetValues<ProviderProtocol>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = protocols.Length;

        async Task RunAsync(ProviderProtocol protocol)
        {
            var (wire, expected) = Success(protocol);
            await using var server = new LoopbackProviderServer(async (stream, token) =>
            {
                await LoopbackProviderServer.HeadersAsync(stream, token, contentType:
                    protocol == ProviderProtocol.Ollama ? "application/x-ndjson" : "text/event-stream");
                if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await LoopbackProviderServer.WriteAsync(stream, wire, token, fragment: 1);
            });
            var events = await ReadAsync(client, Request(server.Endpoint, protocol));
            Assert.IsType<ProviderStreamEvent.Completed>(Assert.Single(events, Terminal));
            Assert.Equal("ok", Assert.Single(events.OfType<ProviderStreamEvent.TextDelta>()).Text);
            Assert.Equal(expected, Assert.Single(receipts, r => r.Model == protocol.ToString()).Tokens);
            Assert.Equal(1, server.RequestCount);
            var captured = await server.NextRequestAsync(Token);
            Assert.Equal(protocol == ProviderProtocol.Ollama ? "application/x-ndjson" : "text/event-stream",
                captured.Headers["Accept"]);
        }

        await Task.WhenAll(protocols.Select(RunAsync));
        Assert.Equal(protocols.Length, receipts.Count);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat)]
    [InlineData(ProviderProtocol.OpenAiResponses)]
    [InlineData(ProviderProtocol.Anthropic)]
    [InlineData(ProviderProtocol.Gemini)]
    [InlineData(ProviderProtocol.Ollama)]
    public async Task EmptyAndMalformedFramesFailOnceWithoutAuthorizingTools(ProviderProtocol protocol)
    {
        using var http = new HttpClient();
        var client = new OpenAiChatClient(http);
        foreach (var wire in new[] { "", protocol == ProviderProtocol.Ollama ? "{bad}\n" : "data: {bad}\n\n" })
        {
            await using var server = new LoopbackProviderServer(async (stream, token) =>
            {
                await LoopbackProviderServer.HeadersAsync(stream, token);
                await LoopbackProviderServer.WriteAsync(stream, wire, token);
            });
            var events = await ReadAsync(client, Request(server.Endpoint, protocol));
            Assert.Equal(ProviderFailureKind.Protocol, Assert.IsType<ProviderStreamEvent.Failed>(
                Assert.Single(events, Terminal)).Failure.Kind);
            Assert.Empty(events.OfType<ProviderStreamEvent.ToolCallsReady>());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponsesSequenceAndTerminalProofCannotBeReplayed(bool duplicateTerminal)
    {
        var first = Sse("""{"type":"response.output_text.delta","sequence_number":1,"delta":"ok"}""");
        var done = Sse("""{"type":"response.completed","sequence_number":2,"response":{"status":"completed","usage":{"input_tokens":3}}}""");
        var wire = first + (duplicateTerminal ? done + done : first + done);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, wire, token);
        });
        using var http = new HttpClient();
        var receipts = 0;
        var client = new OpenAiChatClient(http) { RecordUsage = (_, _) => Interlocked.Increment(ref receipts) };
        var events = await ReadAsync(client, Request(server.Endpoint, ProviderProtocol.OpenAiResponses));
        Assert.Equal(duplicateTerminal, Assert.Single(events, Terminal) is ProviderStreamEvent.Completed);
        Assert.Equal(duplicateTerminal ? 1 : 0, events.OfType<ProviderStreamEvent.Usage>().Count());
        Assert.Equal(1, receipts);
    }

    private static bool Terminal(ProviderStreamEvent item) =>
        item is ProviderStreamEvent.Completed or ProviderStreamEvent.Failed;

    private static async Task<List<ProviderStreamEvent>> ReadAsync(OpenAiChatClient client, OpenAiChatRequest request)
    {
        var events = new List<ProviderStreamEvent>();
        await foreach (var item in client.StreamAsync(request, Token)) events.Add(item);
        return events;
    }

    private static OpenAiChatRequest Request(Uri endpoint, ProviderProtocol protocol)
    {
        var config = new OpenAiChatConfiguration(endpoint, protocol.ToString(), protocol: protocol);
        var chat = JsonSerializer.SerializeToElement(new
        {
            model = config.ApiModel, stream = true, messages = new[] { new { role = "user", content = "hello" } }
        });
        return new OpenAiChatRequest(endpoint, config.CompilePayload(chat), protocol: protocol);
    }

    private static string Sse(string json) => $"data: {json}\n\n";

    private static (string Wire, long Tokens) Success(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.OpenAiChat => (
            Sse("""{"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""") +
            Sse("""{"choices":[],"usage":{"total_tokens":10}}""") + Sse("[DONE]"), 10),
        ProviderProtocol.OpenAiResponses => (
            Sse("""{"type":"response.output_text.delta","sequence_number":1,"delta":"ok"}""") +
            Sse("""{"type":"response.completed","sequence_number":2,"response":{"status":"completed","usage":{"total_tokens":20}}}"""), 20),
        ProviderProtocol.Anthropic => (
            Sse("""{"type":"message_start","message":{"usage":{"input_tokens":25}}}""") +
            Sse("""{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}""") +
            Sse("""{"type":"content_block_stop","index":0}""") +
            Sse("""{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""") +
            Sse("""{"type":"message_delta","usage":{"output_tokens":5}}""") +
            Sse("""{"type":"message_stop"}"""), 30),
        ProviderProtocol.Gemini => (
            Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""") +
            Sse("""{"usageMetadata":{"totalTokenCount":40}}"""), 40),
        ProviderProtocol.Ollama => (
            """{"message":{"content":"ok"},"done":false}""" + "\n" +
            """{"done":true,"prompt_eval_count":45,"eval_count":5}""" + "\n", 50),
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };
}
