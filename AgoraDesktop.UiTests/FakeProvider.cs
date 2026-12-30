using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace AgoraDesktop.UiTests;

internal sealed class FakeProvider : HttpMessageHandler
{
    private readonly Channel<Response> responses = Channel.CreateUnbounded<Response>();
    private int requests;
    internal int Requests => Volatile.Read(ref requests);
    internal int GoCatalogRequests { get; private set; }

    internal Task<Response> NextAsync() => responses.Reader.ReadAsync().AsTask();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.AbsoluteUri == "https://opencode.ai/inference/go/v1/models" && request.Method == HttpMethod.Get)
        {
            GoCatalogRequests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"type":"chat","id":"fixture-chat"}]}""")
            };
        }
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        if (body.RootElement.GetProperty("model").GetString() != WindowChecks.Model)
            throw new InvalidOperationException("Unexpected model");
        var response = new Response();
        Interlocked.Increment(ref requests);
        await responses.Writer.WriteAsync(response, token);
        var content = new StreamContent(response.Body);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    internal sealed class Response : IAsyncDisposable
    {
        private readonly Pipe pipe = new();
        internal Stream Body => pipe.Reader.AsStream();
        internal async Task PushAsync(object delta, string? reason = null)
        {
            var chunk = new { choices = new[] { new { delta, finish_reason = reason } } };
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(chunk)}\n\n"));
        }

        internal Task FinishAsync(string content) => FinishAsync(new { content }, "stop");
        internal Task EndToolsAsync() => FinishAsync(new { }, "tool_calls");

        private async Task FinishAsync(object delta, string reason)
        {
            await PushAsync(delta, reason);
            await pipe.Writer.WriteAsync("data: [DONE]\n\n"u8.ToArray());
            await DisposeAsync();
        }

        public ValueTask DisposeAsync() => pipe.Writer.CompleteAsync();
    }
}
