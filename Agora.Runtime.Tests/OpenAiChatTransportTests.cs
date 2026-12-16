using System.Net;
using System.Text.Json;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiChatTransportTests
{
    private const string Body = "{\"model\":\"synthetic\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"stream\":true,\"opaque\":{\"keep\":1e3}}";
    private const string Finish = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n";
    private const string Partial = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"}}]}\n\n";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ActualWirePreservesPathHeadersBodyAndFragmentedTrailingUsage()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Finish +
                "data: {\"choices\":[],\"usage\":{\"completion_tokens\":4,\"opaque\":true}}\n\ndata: [DONE]\n\n", token, 1);
        });
        using var client = Client();
        var result = await Collect(new OpenAiChatClient(client), Request(server.Endpoint), Token);
        var captured = await server.NextRequestAsync(Token);
        Assert.Equal("/custom/chat/completions?synthetic=1", captured.Target);
        Assert.Equal(Body, captured.Body);
        Assert.Equal("Bearer synthetic-key", captured.Headers["Authorization"]);
        Assert.Equal("synthetic-value", captured.Headers["X-Synthetic"]);
        Assert.Equal("answer", Assert.Single(result.OfType<ProviderStreamEvent.TextDelta>()).Text);
        Assert.True(Assert.Single(result.OfType<ProviderStreamEvent.Usage>()).Data.GetProperty("opaque").GetBoolean());
        Assert.IsType<ProviderStreamEvent.Completed>(result[^1]);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task FinishWithoutDoneClosesKeptOpenResponseAndClientRemainsCallerOwned()
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Finish, token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
            disconnected.TrySetResult();
        });
        using var client = Client();
        var transport = new OpenAiChatClient(client);
        var first = await Collect(transport, Request(server.Endpoint), Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Single(first.OfType<ProviderStreamEvent.Completed>());
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var second = await Collect(transport, Request(server.Endpoint), Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Single(second.OfType<ProviderStreamEvent.Completed>());
        Assert.Equal(2, server.RequestCount);
    }

    [Theory]
    [InlineData("text/event-stream", "{\"error\":{\"message\":\"denied\"}}", "denied")]
    [InlineData("text/plain", "{\"error\":\"quota\"}", "quota")]
    [InlineData("application/json", "plain failure", "plain failure")]
    [InlineData("text/html", "", "HTTP 429")]
    public async Task NonSuccessIsApiFailureIndependentOfContentType(string contentType, string body, string expected)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token, 429, contentType);
            await LoopbackProviderServer.WriteAsync(stream, body, token);
        });
        using var client = Client();
        var result = await Collect(new(client), Request(server.Endpoint), Token);
        var failure = Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(result)).Failure;
        Assert.Equal(ProviderFailureKind.Api, failure.Kind);
        Assert.Equal(expected, failure.Message);
        Assert.Equal(429, failure.HttpStatus);
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData("data: {bad}\n\n", ProviderFailureKind.Protocol)]
    [InlineData("", ProviderFailureKind.Protocol)]
    [InlineData("data: {\"error\":{\"message\":\"stream denied\"}}\n\n", ProviderFailureKind.Api)]
    public async Task PartialStreamNeverRetriesOrClaimsSuccess(string tail, ProviderFailureKind kind)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Partial + tail, token);
        });
        using var client = Client();
        var result = await Collect(new(client), Request(server.Endpoint), Token);
        Assert.Equal("partial", Assert.Single(result.OfType<ProviderStreamEvent.TextDelta>()).Text);
        Assert.Equal(kind, Assert.Single(result.OfType<ProviderStreamEvent.Failed>()).Failure.Kind);
        Assert.Empty(result.OfType<ProviderStreamEvent.Completed>());
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringHeadersOrBodyPropagatesAndClosesResponse(bool afterHeaders)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            if (afterHeaders)
            {
                await LoopbackProviderServer.HeadersAsync(stream, token);
                await LoopbackProviderServer.WriteAsync(stream, Partial, token);
            }
            ready.TrySetResult();
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
            disconnected.TrySetResult();
        });
        using var client = Client();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = ReadUntilCancelled();
        async Task ReadUntilCancelled()
        {
            await foreach (var item in new OpenAiChatClient(client).StreamAsync(Request(server.Endpoint), cancellation.Token))
                if (item is ProviderStreamEvent.TextDelta) consumed.TrySetResult();
        }
        await (afterHeaders ? consumed.Task : ready.Task).WaitAsync(TimeSpan.FromSeconds(5), Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task EarlyConsumerExitReleasesBodyWithoutWaitingForEof()
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Partial, token);
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
            disconnected.TrySetResult();
        });
        using var client = Client();
        await foreach (var item in new OpenAiChatClient(client).StreamAsync(Request(server.Endpoint), Token))
            if (item is ProviderStreamEvent.TextDelta) break;
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task ToolIsReadyOnlyAfterSemanticFinishOverRealHttp()
    {
        const string tool = "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, tool, token, 3);
        });
        using var client = Client();
        var result = await Collect(new(client), Request(server.Endpoint), Token);
        var update = Assert.Single(result.OfType<ProviderStreamEvent.ToolCallUpdate>()).Call;
        var call = Assert.Single(Assert.Single(result.OfType<ProviderStreamEvent.ToolCallsReady>()).Calls);
        Assert.Equal(update.StreamKey, call.StreamKey);
        Assert.Equal("lookup", call.Name);
        Assert.IsType<ProviderStreamEvent.Completed>(result[^1]);
    }

    [Fact]
    public async Task ConnectionFailureIsNetworkErrorWithoutCredentialBearingExceptionText()
    {
        using var client = new HttpClient(new FailingHandler());
        var result = await Collect(new(client), Request(new("http://127.0.0.1:1/synthetic")), Token);
        var failure = Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(result)).Failure;
        Assert.Equal(ProviderFailureKind.Network, failure.Kind);
        Assert.DoesNotContain("synthetic-key", failure.Message);
    }

    [Fact]
    public async Task CancellationAtResponseAcquisitionStillDisposesItsContent()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var stream = new TrackedStream();
        using var client = new HttpClient(new CancellationRaceHandler(cancellation, stream));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Collect(new(client), Request(new("http://127.0.0.1:1/synthetic")), cancellation.Token));
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidBodyReadFailureReleasesContentAndReportsOneNetworkError(bool apiResponse)
    {
        using var stream = new BrokenReadStream();
        using var client = new HttpClient(new BrokenBodyHandler(stream, apiResponse));
        var result = await Collect(new(client), Request(new("http://127.0.0.1:1/synthetic")), Token);
        Assert.True(stream.Disposed);
        var failure = Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(result)).Failure;
        Assert.Equal(ProviderFailureKind.Network, failure.Kind);
        Assert.DoesNotContain("synthetic-key", failure.Message);
    }

    private static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10) };
    private static OpenAiChatRequest Request(Uri endpoint)
    {
        using var document = JsonDocument.Parse(Body);
        return new(endpoint, document.RootElement, "synthetic-key", new Dictionary<string, string> { ["X-Synthetic"] = "synthetic-value" });
    }
    private static async Task<List<ProviderStreamEvent>> Collect(OpenAiChatClient client, OpenAiChatRequest request, CancellationToken token)
    {
        var result = new List<ProviderStreamEvent>();
        await foreach (var item in client.StreamAsync(request, token)) result.Add(item);
        return result;
    }
    private sealed class TrackedStream : MemoryStream
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class CancellationRaceHandler(CancellationTokenSource cancellation, Stream stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        }
    }
    private sealed class BrokenReadStream : MemoryStream
    {
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("unsafe synthetic-key body failure"));
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class BrokenBodyHandler(Stream stream, bool apiResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(apiResponse ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
                { Content = new StreamContent(stream) });
    }
    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("unsafe synthetic-key detail");
    }
}
