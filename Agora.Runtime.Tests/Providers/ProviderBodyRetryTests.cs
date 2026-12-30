using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderBodyRetryTests
{
    [Theory]
    [InlineData(true, false, false, 6)]
    [InlineData(false, false, false, 1)]
    [InlineData(true, true, false, 6)]
    [InlineData(true, false, true, 1)]
    public async Task BodyReadReplayHonorsTransientCausesAndPermanentHttpStatus(bool knownDetail, bool partial, bool apiError, int expected)
    {
        var streams = new List<FailingBody>();
        using var http = new HttpClient(new Handler(() =>
        {
            var body = new FailingBody(partial ? "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n" : "",
                knownDetail ? "THE SERVER RESPONSE COULD NOT BE READ unsafe-key" : "unsafe-key generic read failure");
            streams.Add(body);
            return new HttpResponseMessage(apiError ? HttpStatusCode.BadRequest : HttpStatusCode.OK) { Content = new StreamContent(body) };
        }));
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        var events = new List<ProviderStreamEvent>();
        await foreach (var item in client.StreamWithRetryAsync(_ => Task.FromResult(Request()), TestContext.Current.CancellationToken)) events.Add(item);
        Assert.Equal(expected, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
        var failure = Assert.Single(events.OfType<ProviderStreamEvent.Failed>()).Failure;
        Assert.Equal(ProviderFailureKind.Network, failure.Kind);
        Assert.DoesNotContain("unsafe-key", failure.Message);
        Assert.Equal(expected - 1, events.OfType<ProviderStreamEvent.Retrying>().Count());
        Assert.Equal(partial ? expected : 0, events.OfType<ProviderStreamEvent.TextDelta>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointOwnershipFailureEscapesWithoutTransportReplayAndDisposesStream(bool throwFromCheckpoint)
    {
        using var stream = new FailingBody("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n", "unused");
        int requests = 0;
        using var http = new HttpClient(new Handler(() =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        }));
        var context = new Agora.Execution.ExecutionContext(new RunEffectIdentity("c", 1, "r", 0, "execute"), "m",
            TestContext.Current.CancellationToken,
            (_, _) => throwFromCheckpoint ? throw new InvalidOperationException("checkpoint write rejected") : Task.FromResult(false),
            (_, _) => Task.FromResult(true),
            _ => throw new NotSupportedException(), (_, _, _, _, _) => throw new NotSupportedException());
        var worker = new OpenAiChatWorker(new OpenAiChatClient(http));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ReadPassAsync(context, Request(), retry: true));
        Assert.Equal(1, requests);
        Assert.True(stream.Disposed);
    }

    private static OpenAiChatRequest Request() => new(new Uri("http://127.0.0.1/synthetic"),
        JsonSerializer.SerializeToElement(new { model = "model", stream = true, messages = new[] { new { role = "user", content = "input" } } }));

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond());
    }

    private sealed class FailingBody(string prefix, string detail) : MemoryStream(Encoding.UTF8.GetBytes(prefix))
    {
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Position < Length
            ? base.ReadAsync(buffer, cancellationToken)
            : ValueTask.FromException<int>(new IOException("outer read failure", new IOException(detail)));
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
