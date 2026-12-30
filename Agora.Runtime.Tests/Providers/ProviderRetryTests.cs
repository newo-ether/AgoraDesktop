using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderRetryTests
{
    [Fact]
    public async Task SixAttemptsUseExactScheduleAndOnlyOneTerminalFailure()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: malformed\n\n", cancellation);
        });
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var delays = new List<TimeSpan>();
        var client = new OpenAiChatClient(http) { RetryWait = (delay, _) => { delays.Add(delay); return Task.CompletedTask; } };
        var events = new List<ProviderStreamEvent>();
        int builds = 0;
        await foreach (var item in client.StreamWithRetryAsync(_ => { builds++; return Task.FromResult(Request(server)); }, token)) events.Add(item);
        Assert.Equal(6, server.RequestCount);
        Assert.Equal(6, builds);
        Assert.Equal(new[] { 5, 5, 5, 30, 30 }, delays.Select(d => (int)d.TotalSeconds));
        Assert.Equal(5, events.OfType<ProviderStreamEvent.Retrying>().Count());
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Empty(events.OfType<ProviderStreamEvent.Completed>());
    }

    [Theory]
    [InlineData("content", "partial")]
    [InlineData("reasoning_content", "thought")]
    public async Task TransientFailureAfterOutputUsesTheSameBoundedReplayBudget(string field, string value)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"" + field + "\":\"" + value + "\"}}]}\n\ndata: malformed\n\n", cancellation);
        });
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        var events = new List<ProviderStreamEvent>();
        await foreach (var item in client.StreamWithRetryAsync(_ => Task.FromResult(Request(server)), token)) events.Add(item);
        Assert.Equal(6, server.RequestCount);
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Equal(5, events.OfType<ProviderStreamEvent.Retrying>().Count());
    }

    [Fact]
    public async Task RetryRebuildsLateBoundPromptWithoutChangingRunAndLeavesNoErrorOnSuccess()
    {
        var token = TestContext.Current.CancellationToken;
        int requestCount = 0;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            int request = Interlocked.Increment(ref requestCount);
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, request == 1 ? "data: {\"choices\":[{\"delta\":{\"content\":\"discard\"}}]}\n\ndata: malformed\n\n" :
                "data: {\"choices\":[{\"delta\":{\"content\":\"success\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        int resolved = 0;
        var config = new OpenAiChatConfiguration(server.Endpoint, "model", systemPrompt: _ =>
            ValueTask.FromResult<string?>("prompt " + Interlocked.Increment(ref resolved)));
        var run = await runtime.SendAsync("c", "input", config, token: token);
        var result = await run!.Completion.WaitAsync(token);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.True(result.Persisted);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
        Assert.Equal("prompt 1", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("prompt 2", second.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        var graph = runtime.Store.ReadSnapshot("c")!;
        Assert.Single(graph.Runs);
        var output = graph.Messages.Single(m => m.Role == Agora.Storage.StoredMessageRole.Model).Payload.Element;
        Assert.Equal("success", output.GetProperty("text").GetString());
        Assert.Equal(0, output.GetProperty("retryAttempt").GetInt32());
        Assert.False(output.TryGetProperty("errorCode", out _));
        Assert.DoesNotContain("discard", output.GetRawText());
        Assert.DoesNotContain("error", output.GetRawText());
    }

    [Fact]
    public async Task StopCancelsRetryDelayWithoutAnotherRequest()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: malformed\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run = await runtime.SendAsync("c", "input", new OpenAiChatConfiguration(server.Endpoint, "model"), token: token);
        while (runtime.Store.ReadSnapshot("c")?.Messages.Any(m => m.Payload.Element.TryGetProperty("retryAttempt", out var retry) && retry.GetInt32() == 1) != true)
            await Task.Delay(10, token);
        await runtime.Host.OpenConversation("c").StopAsync(token);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion.WaitAsync(token)).Status);
        Assert.Equal(1, server.RequestCount);
        var stopped = runtime.Store.ReadSnapshot("c")!.Messages.Single(m => m.Role == Agora.Storage.StoredMessageRole.Model);
        var error = MessagePresentation.Content(stopped, false, "timeline", "card", "fallback").ErrorContent;
        Assert.Equal("The server response could not be read.", error?.ErrorText);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, true)]
    [InlineData(HttpRequestError.SecureConnectionError, false)]
    [InlineData(HttpRequestError.ConnectionError, true)]
    public async Task OnlyEligibleOpeningFailuresReplay(HttpRequestError kind, bool expectedRetry)
    {
        int count = 0;
        using var http = new HttpClient(new FailureHandler(() =>
        {
            count++;
            throw new HttpRequestException(kind, "synthetic transport failure");
        }));
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        var events = new List<ProviderStreamEvent>();
        var request = new OpenAiChatRequest(new Uri("http://127.0.0.1/test"), JsonSerializer.SerializeToElement(new
            { model = "model", stream = true, messages = new[] { new { role = "user", content = "input" } } }));
        await foreach (var item in client.StreamWithRetryAsync(_ => Task.FromResult(request), TestContext.Current.CancellationToken)) events.Add(item);
        Assert.Equal(expectedRetry ? 6 : 1, count);
        Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Equal(expectedRetry ? 5 : 0, events.OfType<ProviderStreamEvent.Retrying>().Count());
    }

    [Fact]
    public void GenericBodyReadFailureIsNotRetryableWithoutMatchingDetail() =>
        Assert.False(ProviderRetryPolicy.CanRetry(new(ProviderFailureKind.Network, "The Provider connection failed."), false));

    private sealed class FailureHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }

    private static OpenAiChatRequest Request(LoopbackProviderServer server) => new(server.Endpoint,
        JsonSerializer.SerializeToElement(new { model = "model", stream = true, messages = new[] { new { role = "user", content = "input" } } }));
}
