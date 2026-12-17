using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiSearchTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> Import(DesktopRuntime runtime)
    {
        var source = Path.Combine(runtime.Paths.Root, "history.json");
        await File.WriteAllTextAsync(source, """
            [{"uuid":"c","name":"Title only","chat_messages":[{"uuid":"u","sender":"human","text":"FooFoo"},
              {"uuid":"a","sender":"assistant","text":"Second foo"}]}]
            """, Token);
        using var prepared = await ExternalHistory.PrepareAsync(source, true, Path.Combine(runtime.Paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);
        return Assert.Single(runtime.Store.ReadConversations()).Id;
    }

    [Fact]
    public async Task SearchProjectsTitlesAndOrderedOffsetsWithInterruptibleReader()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string chat = await Import(runtime);
        var store = runtime.Store;
        var title = Assert.Single(WebBrowserSession.Search(store, "only", null, Token));
        Assert.Equal(chat, JsonSerializer.SerializeToElement(title).GetProperty("id").GetString());
        var hits = WebBrowserSession.Search(store, "FOO", chat, Token);
        Assert.Equal([0, 3, 7], hits.Select(hit => JsonSerializer.SerializeToElement(hit).GetProperty("start").GetInt32()));
        using var stop = new CancellationTokenSource();
        using (var rows = store.ReadSelectedText(chat, stop.Token).GetEnumerator())
        {
            Assert.True(rows.MoveNext());
            Assert.True(rows.MoveNext());
            stop.Cancel();
            Assert.Throws<OperationCanceledException>(() => { rows.MoveNext(); });
        }
        Assert.NotNull(store.ReadSnapshot(chat));
    }

    [Fact]
    public async Task DraftInvalidationsAreScopedAndLateSearchResultsAreDiscarded()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var first = new Socket();
        using var second = new Socket();
        var a = new WebBrowserSession(runtime, first, "session-a").ServeAsync(timeout.Token);
        var b = new WebBrowserSession(runtime, second, "session-b").ServeAsync(timeout.Token);
        try
        {
            first.Send(new { type = "open", seq = 1 });
            second.Send(new { type = "open", seq = 1 });
            await first.Until("context", timeout.Token);
            await second.Until("context", timeout.Token);
            first.Send(new { type = "draft", seq = 1, text = "private", revision = 1 });
            var own = await first.Next(timeout.Token);
            Assert.Equal("composer", own.GetProperty("type").GetString());
            Assert.Equal("private", own.GetProperty("text").GetString());
            runtime.ConfigureAppearance(new(ToolDisplay: "timeline"));
            var other = await second.Next(timeout.Token);
            Assert.Equal("display", other.GetProperty("type").GetString());
            Assert.Equal("timeline", other.GetProperty("toolCallDisplayMode").GetString());
            await first.Until("context", timeout.Token);
            first.Send(new { type = "search", revision = 7, text = "current" });
            first.Send(new { type = "search", revision = 6, text = "stale" });
            var search = await first.Until("search", timeout.Token);
            Assert.Equal(7, search.GetProperty("revision").GetInt32());
            first.Send(new { type = "search", revision = 8, text = "" });
            Assert.Equal(8, (await first.Next(timeout.Token)).GetProperty("revision").GetInt32());
        }
        finally
        {
            first.End();
            second.End();
            await Task.WhenAll(a, b);
        }
    }

    private sealed class Socket : WebSocket
    {
        private readonly Channel<byte[]> requests = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        public void Send(object message) => requests.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));
        public void End() => requests.Writer.TryComplete();
        public ValueTask<JsonElement> Next(CancellationToken token) => events.Reader.ReadAsync(token);
        public async Task<JsonElement> Until(string type, CancellationToken token)
        {
            while (true)
            {
                var frame = await Next(token);
                if (frame.GetProperty("type").GetString() == type) return frame;
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            events.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await requests.Reader.WaitToReadAsync(cancellationToken)) return new(0, WebSocketMessageType.Close, true);
            var bytes = await requests.Reader.ReadAsync(cancellationToken);
            bytes.CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override void Abort() => End();
        public override void Dispose() => End();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken cancellationToken)
            => CloseOutputAsync(closeStatus, description, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken cancellationToken)
        {
            End();
            return Task.CompletedTask;
        }
    }
}
