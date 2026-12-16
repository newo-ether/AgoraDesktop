using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpTransportTests
{
    [Fact]
    public async Task LegacySseRoutesResponsesAndCancellationDoesNotReplayMutation()
    {
        using var events = new EventStream();
        var methods = new List<string>();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                events.Publish("event: endpoint\ndata: /messages?session=synthetic\n\n");
                return new(HttpStatusCode.OK) { Content = new StreamContent(events) };
            }
            Assert.Equal("/messages?session=synthetic", request.RequestUri!.PathAndQuery);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = document.RootElement;
            string method = root.GetProperty("method").GetString()!;
            methods.Add(method);
            if (root.TryGetProperty("id", out var id))
            {
                if (method == "tools/call") called.TrySetResult();
                else events.Publish("event: message\ndata: " + JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.GetInt64(),
                    result = method == "initialize" ? (object)new { protocolVersion = "2024-11-05" } : new { tools = Array.Empty<object>() } }) + "\n\n");
            }
            return new(HttpStatusCode.Accepted);
        }));
        await using var client = new McpClient(http, Configuration(McpTransport.ServerSentEvents));
        Assert.Empty(await client.ListToolsAsync(TestContext.Current.CancellationToken));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var arguments = JsonDocument.Parse("{}");
        var call = client.CallAsync("blocked", arguments.RootElement, cancellation.Token);
        await called.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list", "tools/call" }, methods);
    }

    [Fact]
    public async Task LegacyEndpointCannotForwardHeadersToAnotherOrigin()
    {
        int posts = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Post) Interlocked.Increment(ref posts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                "event: endpoint\ndata: http://other.test/messages\n\n", Encoding.UTF8, "text/event-stream") });
        }));
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(Configuration(McpTransport.ServerSentEvents), TestContext.Current.CancellationToken);
        Assert.Equal("error", Assert.Single(registry.Snapshots).Status);
        Assert.Empty(registry.Tools);
        Assert.Equal(0, posts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedResponseCannotPublishTools(bool sse)
    {
        string body = new string('x', 8 * 1024 * 1024 + 1);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(sse ? "data: " + body + "\n\n" : body, Encoding.UTF8, sse ? "text/event-stream" : "application/json") })));
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(Configuration(), TestContext.Current.CancellationToken);
        Assert.Equal("error", Assert.Single(registry.Snapshots).Status);
        Assert.Empty(registry.Tools);
    }

    private static McpServerConfiguration Configuration(McpTransport transport = McpTransport.StreamableHttp) =>
        new("test", "Synthetic", new Uri("http://127.0.0.1/mcp"), transport, true);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class EventStream : Stream
    {
        private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] current = [];
        private int offset;
        public void Publish(string text) => chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (offset == current.Length) { current = await chunks.Reader.ReadAsync(cancellationToken); offset = 0; }
            int count = Math.Min(buffer.Length, current.Length - offset);
            current.AsMemory(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
