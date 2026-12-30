using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Agora.Execution;
using Agora.Execution.Sync;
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
        var title = Assert.Single(WebBrowserSearch.Search(store.ReadSelectedText(null, Token), "only", null, Token));
        Assert.Equal(chat, JsonSerializer.SerializeToElement(title).GetProperty("id").GetString());
        var hits = WebBrowserSearch.Search(store.ReadSelectedText(chat, Token), "FOO", chat, Token);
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
            var searching = await first.Until("search", timeout.Token);
            Assert.Equal(7, searching.GetProperty("revision").GetInt32());
            // Android WebUiSync.kt announces the scan before running it, so the browser can
            // show its spinner without waiting for a slow store pass.
            Assert.True(searching.GetProperty("searching").GetBoolean());
            Assert.Empty(searching.GetProperty("items").EnumerateArray());
            var search = await first.Until("search", timeout.Token);
            Assert.Equal(7, search.GetProperty("revision").GetInt32());
            Assert.False(search.GetProperty("searching").GetBoolean());
            first.Send(new { type = "search", revision = 8, text = "" });
            var blank = await first.Until("search", timeout.Token);
            Assert.Equal(8, blank.GetProperty("revision").GetInt32());
            Assert.False(blank.GetProperty("searching").GetBoolean());
            Assert.Empty(blank.GetProperty("items").EnumerateArray());
        }
        finally
        {
            first.End();
            second.End();
            await Task.WhenAll(a, b);
        }
    }

    [Fact]
    public async Task BrowserDeleteRequiresTheSameScopeTargetAndSingleUseConfirmation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string id = await Import(runtime);
        string pair = new('a', 64);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var socket = new Socket();
        var session = new WebBrowserSession(runtime, socket, "delete-test");
        var run = session.ServeAsync(timeout.Token);
        var actions = new DeleteCommands(socket, session.Id, id, timeout.Token);
        try
        {
            socket.Send(new { type = "open", seq = 1 });
            await socket.Until("context", timeout.Token);
            var local = await actions.Preview();
            Assert.Null(local.GetProperty("device").GetString());
            var root = runtime.Store.ShareSync(pair, id);
            Assert.False(await actions.Confirm(local));
            Assert.Null((await actions.Preview()).GetProperty("requestId").GetString());
            Assert.Equal(root, runtime.Store.ActiveSyncRoot(pair, id));
            var snapshot = runtime.Store.ReadChatHeader(id)!;
            Assert.Throws<InvalidOperationException>(() => runtime.Store.DeleteConversation(snapshot, localOnly: true));
            runtime.Store.UnshareSync(pair, id);
            var second = await actions.Preview();
            Assert.False(await actions.Confirm(second, "wrong-id"));
            Assert.False(await actions.Confirm(second));
            Assert.NotNull(runtime.Store.ReadChatHeader(id));
            Assert.True(await actions.Confirm(await actions.Preview()));
            Assert.Null(runtime.Store.ReadChatHeader(id));
        }
        finally { socket.End(); await run; }
    }

    private static PeerSyncService PairedDevice(DesktopRuntime runtime)
    {
        var folder = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "test-sync"));
        var profile = new PeerProfile("127.0.0.1", [], [], [], [], [], [1, 2, 3],
            Wire.Pack(new object[] { new byte[32], new byte[32], new byte[32] }), Enabled: false);
        File.WriteAllBytes(Path.Combine(folder.FullName, "device.v1"), runtime.LocalProtection.Protect(
            "peer/device.v1", JsonSerializer.SerializeToUtf8Bytes(profile), true));
        return new PeerSyncService(runtime.Store, folder.FullName, runtime);
    }

    [Fact]
    public async Task DrawerTakesTheEligiblePrefixAfterFilteringAndIgnoresOldPageTokens()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using (var db = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(db, """
                WITH RECURSIVE ids(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM ids WHERE i<209)
                INSERT INTO conversations(id,title,model_id,last_updated,data_changed_at,unread,payload)
                SELECT 'chat-'||i,'Row '||i,NULL,1000-i/2,i,i%2,
                    CASE WHEN i%4=0 THEN '{"taskId":"scheduled"}'
                         WHEN i%9=0 THEN '{"taskId":null,"isPinned":true}'
                         ELSE '{}' END FROM ids;
                """);
        var expected = runtime.ReadChatCatalog().Select(row => row.Id).ToArray();
        Assert.InRange(expected.Length, 81, 159);
        var blocked = expected.Take(20).ToHashSet(StringComparer.Ordinal);
        var filtered = runtime.Store.ReadConversations(false, page: new(81, blocked));
        Assert.Equal(expected.Skip(20).Take(81), filtered.Select(row => row.Id));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new Socket();
        var serving = new WebBrowserSession(runtime, socket, "page").ServeAsync(timeout.Token);
        async Task CheckPage(int limit)
        {
            var frame = await socket.Until("conversations", timeout.Token);
            Assert.Equal(limit, frame.GetProperty("limit").GetInt32());
            Assert.Equal(expected.Length > limit, frame.GetProperty("hasMore").GetBoolean());
            Assert.Equal(expected.Take(limit), frame.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetString()));
        }
        try
        {
            await CheckPage(80);
            socket.Send(new { type = "list_more", tokens = 80 });
            await CheckPage(160);
            socket.Send(new { type = "list_more", tokens = 80 });
            await CheckPage(160);
        }
        finally { socket.End(); await serving.WaitAsync(timeout.Token); }
    }

    [Fact]
    public async Task StaleScopedWatchCannotSubscribeAfterReopeningTheSameConversation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string id = await Import(runtime);
        var message = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot(id)!).Last().Id;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new Socket();
        var run = new WebBrowserSession(runtime, socket, "watch").ServeAsync(timeout.Token);
        try
        {
            foreach (long seq in new[] { 1L, 2L })
            {
                socket.Send(new { type = "open", seq, conversationId = id });
                await socket.Until("context", timeout.Token);
            }
            socket.Send(new { type = "watch", seq = 1, conversationId = id, messageIds = new[] { message } });
            socket.Send(new { type = "watch", seq = 2, conversationId = "old", messageIds = new[] { message } });
            socket.Send(new { type = "search", revision = 1, text = "" });
            Assert.Equal("search", (await socket.Next(timeout.Token)).GetProperty("type").GetString());
            socket.Send(new { type = "watch", messageIds = new[] { message } });
            var body = await socket.Until("payload", timeout.Token);
            Assert.Equal(message, body.GetProperty("message").GetProperty("id").GetString());
            Assert.Equal(2, body.GetProperty("seq").GetInt32());
        }
        finally { socket.End(); await run; }
    }

    [Fact]
    public async Task BranchPreviewRejectsChangedRowsEvenWhenTheHeaderMatches()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string id = await Import(runtime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new Socket();
        var session = new WebBrowserSession(runtime, socket, "branch-preview");
        var run = session.ServeAsync(timeout.Token);
        var actions = new DeleteCommands(socket, session.Id, id, timeout.Token);
        try
        {
            socket.Send(new { type = "open", seq = 1, conversationId = id });
            await socket.Until("context", timeout.Token);
            var message = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot(id)!).Last().Id;
            var preview = await actions.Preview(message);
            var header = runtime.Store.ReadChatHeader(id);
            using (var db = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            using (var update = db.CreateCommand())
            {
                update.CommandText = "UPDATE messages SET payload=json_set(payload,'$.text','replacement') WHERE id=$id";
                update.Parameters.AddWithValue("$id", message);
                Assert.Equal(1, update.ExecuteNonQuery());
            }
            Assert.Equal(header, runtime.Store.ReadChatHeader(id));
            Assert.False(await actions.ConfirmBranch(preview, message));
            Assert.Contains(runtime.Store.ReadSnapshot(id)!.Messages, row => row.Id == message);
            Assert.False(await actions.ConfirmBranch(preview, message));
            Assert.True(await actions.ConfirmBranch(await actions.Preview(message), message));
        }
        finally { socket.End(); await run; }
    }

    [Fact]
    public async Task BrowserDrawerFollowsPairRestorationAndSharingWithoutOpeningChat()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string id = await Import(runtime);
        using var service = PairedDevice(runtime);
        await service.ShareAsync(id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new Socket();
        var run = new WebBrowserSession(runtime, socket, "drawer-test").ServeAsync(timeout.Token);
        async Task<string?> NextStatus()
        {
            var catalog = await socket.Until("conversations", timeout.Token);
            return catalog.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("id").GetString() == id)
                .GetProperty("syncStatus").GetString();
        }
        try
        {
            Assert.Null(await NextStatus());
            runtime.BrowserSync = service;
            Assert.Equal("Paused", await NextStatus());
            await service.UnshareAsync(id);
            Assert.Null(await NextStatus());
        }
        finally { socket.End(); await run; }
    }

    [Fact]
    public async Task BrowserDeleteMovesSharedConversationToTrashAndRejectsStoppedSharing()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string id = await Import(runtime);
        using var service = PairedDevice(runtime);
        runtime.BrowserSync = service;
        var pair = runtime.Store.NewChatSync.Pair!;
        runtime.Store.ShareSync(pair, id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var socket = new Socket();
        var session = new WebBrowserSession(runtime, socket, "delete-test");
        var run = session.ServeAsync(timeout.Token);
        var actions = new DeleteCommands(socket, session.Id, id, timeout.Token);
        try
        {
            socket.Send(new { type = "open", seq = 1, conversationId = id });
            await socket.Until("context", timeout.Token);
            var shared = await actions.Preview();
            Assert.Equal("Desktop · Android · " + service.PhoneTag, shared.GetProperty("device").GetString());
            var message = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot(id)!).Last().Id;
            var branch = await actions.Preview(message);
            Assert.Equal(shared.GetProperty("device").GetString(), branch.GetProperty("device").GetString());
            Assert.False(await actions.Confirm(branch)); // A branch confirmation cannot trash the chat.
            var staleBranch = await actions.Preview(message);
            runtime.Store.UnshareSync(pair, id);
            Assert.False(await actions.ConfirmBranch(staleBranch, message));
            runtime.Store.ShareSync(pair, id);
            var staleChat = await actions.Preview();
            runtime.Store.UnshareSync(pair, id);
            Assert.False(await actions.Confirm(staleChat));
            Assert.NotNull(runtime.Store.ReadChatHeader(id));
            runtime.Store.ShareSync(pair, id);
            Assert.True(await actions.Confirm(await actions.Preview()));
            Assert.Null(runtime.Store.ReadChatHeader(id));
            var item = Assert.Single(runtime.Store.ListSyncItems(pair), row => row.Id == id);
            Assert.True(item.Deleted > 0 && !item.Purged);
        }
        finally { socket.End(); await run; }
    }

    private sealed class DeleteCommands(Socket socket, string connectionId, string id, CancellationToken token)
    {
        private int action;
        public Task<JsonElement> Preview(string? messageId = null)
        {
            socket.Send(new { type = "conversation_delete_preview", conversationId = id, messageId, connectionId, seq = 1, actionId = ++action });
            return socket.Until("conversation_delete_preview", token);
        }

        public async Task<bool> ConfirmBranch(JsonElement preview, string messageId)
        {
            socket.Send(new { type = "delete", conversationId = id, messageId, connectionId, seq = 1,
                actionId = ++action, requestId = preview.GetProperty("requestId").GetString() });
            return (await socket.Until("row_action", token)).GetProperty("success").GetBoolean();
        }

        public async Task<bool> Confirm(JsonElement preview, string? target = null)
        {
            socket.Send(new { type = "conversation_delete", conversationId = target ?? id, connectionId, seq = 1,
                actionId = ++action, requestId = preview.GetProperty("requestId").GetString() });
            return (await socket.Until("conversation_delete", token)).GetProperty("success").GetBoolean();
        }
    }

    internal sealed class Socket : WebSocket
    {
        public Func<JsonElement, CancellationToken, Task>? Sending { get; set; }
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            var frame = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
            events.Writer.TryWrite(frame);
            return Sending?.Invoke(frame, cancellationToken) ?? Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await requests.Reader.WaitToReadAsync(cancellationToken))
            {
                Closed.TrySetResult();
                return new(0, WebSocketMessageType.Close, true);
            }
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
