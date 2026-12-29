using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Providers;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> Import(DesktopRuntime runtime, string json)
    {
        var source = Path.Combine(runtime.Paths.Root, "history.json");
        await File.WriteAllTextAsync(source, json, Token);
        using var prepared = await ExternalHistory.PrepareAsync(source, true, Path.Combine(runtime.Paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);
        return Assert.Single(runtime.Store.ReadConversations()).Id;
    }

    // Android AnthropicModelId + FamilyEnvelopeCosts + ContextCostModels.familyOfModelName:
    // the tool-use preamble only exists for the Anthropic family and takes the largest
    // published row when the id names no known version.
    [Theory]
    [InlineData("claude-opus-4-5", 546)]
    [InlineData("claude-opus-4-7", 743)]
    [InlineData("claude-opus-5-5", 315)]
    [InlineData("claude-sonnet-4-5", 546)]
    [InlineData("claude-haiku-3-5", 291)]
    [InlineData("anthropic/claude-opus-4-1", 345)]
    [InlineData("claude-3-7-sonnet", 743)]
    [InlineData("claude-opus-4", 345)]
    [InlineData("gpt-5", 0)]
    [InlineData("gemini-3-pro", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void AnthropicToolSetOverheadMatchesCompose(string? model, int expected) =>
        Assert.Equal(expected, AnthropicEnvelope.ToolSetOverheadTokens(model));

    [Fact]
    public void ServiceTiersFollowComposeOfficialLists()
    {
        // A relay's model id proves nothing about official tier availability.
        Assert.Equal(DesktopThinkingOptions.ServiceTiers, DesktopThinkingOptions.AvailableServiceTiers("gpt-5.2-pro", false));
        Assert.Equal(["auto", "default", "flex", "fast", "ultrafast"],
            DesktopThinkingOptions.AvailableServiceTiers("gpt-5.6-sol", true));
        Assert.Equal(["auto", "default", "flex", "fast"], DesktopThinkingOptions.AvailableServiceTiers("gpt-5.5", true));
        Assert.Equal(["auto", "default"], DesktopThinkingOptions.AvailableServiceTiers("gpt-5.2-pro", true));
        Assert.Equal(["auto", "default", "fast"], DesktopThinkingOptions.AvailableServiceTiers("gpt-4o", true));
        Assert.Equal(DesktopThinkingOptions.ServiceTiers, DesktopThinkingOptions.AvailableServiceTiers("gpt-9", true));
        Assert.Equal("fast", OpenAiChatConfiguration.MappedServiceTier("ultrafast", "gpt-5.5", true));
        Assert.Equal("ultrafast", OpenAiChatConfiguration.MappedServiceTier("ultrafast", "gpt-5.6-sol", true));
        Assert.Equal("default", OpenAiChatConfiguration.MappedServiceTier("fast", "gpt-5.2-pro", true));
        Assert.Equal("default", OpenAiChatConfiguration.MappedServiceTier("flex", "gpt-5.2-pro", true));
        Assert.Equal("flex", OpenAiChatConfiguration.MappedServiceTier("flex", "gpt-5", true));
        Assert.Equal("auto", OpenAiChatConfiguration.MappedServiceTier("auto", "gpt-5.6-sol", false));
    }

    [Fact]
    public void LinkedImagesKeepTheMediaRouteAndDoNotPublishPaths()
    {
        string metadata = JsonSerializer.Serialize(new { items = new object[]
        {
            new { type = "file", file_name = "notes.txt", text_content = "notes" },
            new { type = "image", storage = "app_private", originalUri = "private/photo.png", file_name = "photo.png" },
            new { type = "image", storage = "app_private", originalUri = "private/lost.png", unavailable = true }
        } });
        var message = new StoredMessage("m", "c", null, "r", 1, StoredMessageRole.User,
            StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(new
            {
                images = new[] { "private/inline.png" }, attachmentMeta = metadata
            })));
        var entries = JsonSerializer.SerializeToElement(WebBrowserSession.HistoryAttachments(message));
        Assert.DoesNotContain("private/", entries.GetRawText());
        Assert.Equal("image", entries[2].GetProperty("type").GetString());
        string? Route(int index) => WebBrowserSession.MediaReference(message,
            ["", "api", "message-attachments", "c", "m", index.ToString()], index);
        Assert.Equal("private/inline.png", Route(0));
        Assert.Null(Route(1));
        Assert.Equal("private/photo.png", Route(2));
        Assert.Null(Route(3));
        Assert.Null(Route(-1));
    }

    [Fact]
    public async Task AttachmentProjectsComposeComposerFields()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var session = new WebBrowserSession(runtime, new IdleSocket(), "attachments");

        var linked = session.Attachment(new DraftAttachment("link", "photo.png", "private/path.png", "private/path.png", "ready", AsFile: true));
        Assert.Equal("image", linked["type"]!.GetValue<string>());
        Assert.Null(linked["preparedImageTokens"]);
        Assert.DoesNotContain("private/path", linked.ToJsonString());

        var image = session.Attachment(new DraftAttachment("image", "photo.png", "staged/photo.png", @"C:\tmp\photo.png", "ready"));
        Assert.Equal("image", image["id"]!.GetValue<string>());
        Assert.Equal("image", image["type"]!.GetValue<string>());
        Assert.Equal("photo.png", image["name"]!.GetValue<string>());
        Assert.Equal("READY", image["state"]!.GetValue<string>());
        Assert.Equal("APP_PRIVATE", image["storage"]!.GetValue<string>());
        Assert.False(image["canChange"]!.GetValue<bool>());
        Assert.False(image["canLink"]!.GetValue<bool>());
        Assert.True(image["canEmbed"]!.GetValue<bool>());
        Assert.False(image["blocked"]!.GetValue<bool>());
        Assert.False(image["unavailable"]!.GetValue<bool>());
        Assert.True(image["staged"]!.GetValue<bool>());
        Assert.Equal(1024, image["tokensPerImage"]!.GetValue<int>());
        Assert.Equal(1, image["preparedImageCount"]!.GetValue<int>());
        Assert.Equal(1024, image["preparedImageTokens"]!.GetValue<int>());
        Assert.False(image["lazyPages"]!.GetValue<bool>());
        Assert.Equal(0, image["pagePreviewCount"]!.GetValue<int>());
        Assert.Equal(0, image["framePreviewCount"]!.GetValue<int>());
        Assert.False(image.ContainsKey("text"));
        Assert.False(image.ContainsKey("pageCount"));
        Assert.False(image.ContainsKey("durationMs"));
        Assert.False(image.ContainsKey("frameCount"));
        Assert.False(image.ContainsKey("intervalMs"));
        Assert.False(image.ContainsKey("defaultFrameCount"));
        Assert.False(image.ContainsKey("selectedPages"));
        Assert.False(image.ContainsKey("originalPages"));

        // Only a prepared image is priced; a pending one keeps the provisional reservation.
        var pending = session.Attachment(new DraftAttachment("pending", "p.png", "s", @"C:\p.png", "processing"));
        Assert.Equal(1024, pending["tokensPerImage"]!.GetValue<int>());
        Assert.False(pending.ContainsKey("preparedImageCount"));
        Assert.Equal("PROCESSING", pending["state"]!.GetValue<string>());

        var pdf = session.Attachment(new DraftAttachment("pdf", "doc.pdf", "s", "s", "selecting", Type: "pdf",
            PageCount: 30, Previews: ["a", "b", "c"]));
        Assert.Equal("PROCESSING", pdf["state"]!.GetValue<string>());
        Assert.True(pdf["lazyPages"]!.GetValue<bool>());
        Assert.Equal(30, pdf["pageCount"]!.GetValue<int>());
        Assert.Equal(3, pdf["pagePreviewCount"]!.GetValue<int>());
        Assert.Equal(1024, pdf["tokensPerImage"]!.GetValue<int>());
        Assert.False(pdf.ContainsKey("preparedImageCount"));

        var eager = session.Attachment(new DraftAttachment("pdf2", "doc.pdf", "s", "s", "ready", Type: "pdf",
            PageCount: 24, Artifacts: ["a", "b"]));
        Assert.False(eager["lazyPages"]!.GetValue<bool>());
        Assert.Equal(2, eager["preparedImageCount"]!.GetValue<int>());
        Assert.Equal(2048, eager["preparedImageTokens"]!.GetValue<int>());

        var video = session.Attachment(new DraftAttachment("v", "clip.mp4", "s", "s", "ready", Type: "video",
            DurationMs: 8000, Artifacts: ["1", "2", "3", "4", "5"], FrameCount: 3, IntervalMs: 2666));
        Assert.Equal(5, video["framePreviewCount"]!.GetValue<int>());
        Assert.Equal(5, video["preparedImageCount"]!.GetValue<int>());
        Assert.Equal(5120, video["preparedImageTokens"]!.GetValue<int>());
        Assert.Equal(8000L, video["durationMs"]!.GetValue<long>());
        Assert.Equal(3, video["frameCount"]!.GetValue<int>());
        Assert.Equal(2666L, video["intervalMs"]!.GetValue<long>());
        Assert.Equal(3, video["defaultFrameCount"]!.GetValue<int>());
        Assert.Equal(1024, video["tokensPerImage"]!.GetValue<int>());

        var file = session.Attachment(new DraftAttachment("f", "note.txt", "s", "s", "ready", Type: "file", Text: "hello"));
        Assert.Equal("hello", file["text"]!.GetValue<string>());
        Assert.False(file.ContainsKey("tokensPerImage"));
        Assert.False(file.ContainsKey("preparedImageCount"));
        Assert.False(file.ContainsKey("preparedImageTokens"));
        Assert.Equal(0, file["pagePreviewCount"]!.GetValue<int>());
        Assert.Equal(0, file["framePreviewCount"]!.GetValue<int>());
        var unread = session.Attachment(new DraftAttachment("f2", "note.txt", "s", "s", "selecting", Type: "file", Text: "hello"));
        Assert.False(unread.ContainsKey("text"));

        var pages = session.Attachment(new DraftAttachment("p", "d.pdf", "s", "s", "ready", Type: "pdf",
            PageCount: 2, SelectedPages: [3, 1]));
        Assert.Equal([1, 3], pages["selectedPages"]!.AsArray().Select(page => page!.GetValue<int>()).ToArray());
        Assert.Equal([1, 3], pages["originalPages"]!.AsArray().Select(page => page!.GetValue<int>()).ToArray());
    }

    [Fact]
    public async Task GlobalSearchProjectsComposeScoreRoleAndBoundedSnippet()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string chat = await Import(runtime, """
            [{"uuid":"c","name":"Search parity","chat_messages":[
              {"uuid":"m1","sender":"human","text":"0123456789012345678901234567890123 needle tail"},
              {"uuid":"m2","sender":"assistant","text":"reply with needle inside"}]}]
            """);
        var rows = WebBrowserSession.Search(runtime.Store, "NEEDLE", null, Token);
        var item = JsonSerializer.SerializeToElement(Assert.Single(rows), JsonSerializerOptions.Web);
        Assert.Equal(chat, item.GetProperty("id").GetString());
        Assert.Equal("Search parity", item.GetProperty("title").GetString());
        Assert.Equal(0, item.GetProperty("score").GetInt32());
        var snippets = item.GetProperty("snippets").EnumerateArray().ToArray();
        Assert.Equal(2, snippets.Length);
        Assert.Equal("USER", snippets[0].GetProperty("role").GetString());
        string first = snippets[0].GetProperty("text").GetString()!;
        Assert.StartsWith("…", first);
        Assert.Contains("needle", first);
        Assert.Equal("MODEL", snippets[1].GetProperty("role").GetString());
        Assert.Equal("reply with needle inside", snippets[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ConversationSearchProjectsOccurrenceKeyAndDropsHiddenMarkdownMatches()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string chat = await Import(runtime, """
            [{"uuid":"c","name":"Search parity","chat_messages":[
              {"uuid":"m1","sender":"human","text":"needle needle"},
              {"uuid":"m2","sender":"assistant","text":"See [site](https://example.com) and example"}]}]
            """);
        var messages = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot(chat)!);
        string user = messages[0].Id, model = messages[1].Id;

        var hits = WebBrowserSession.Search(runtime.Store, "needle", chat, Token)
            .Select(hit => JsonSerializer.SerializeToElement(hit, JsonSerializerOptions.Web)).ToArray();
        Assert.Equal(2, hits.Length);
        Assert.Equal(user, hits[0].GetProperty("messageId").GetString());
        Assert.Equal(0, hits[0].GetProperty("start").GetInt32());
        Assert.Equal(6, hits[0].GetProperty("endExclusive").GetInt32());
        Assert.Equal(0, hits[0].GetProperty("occurrence").GetInt32());
        Assert.Equal($"{user}:0:6", hits[0].GetProperty("key").GetString());
        Assert.Equal(user, hits[1].GetProperty("messageId").GetString());
        Assert.Equal(7, hits[1].GetProperty("start").GetInt32());
        Assert.Equal(13, hits[1].GetProperty("endExclusive").GetInt32());
        Assert.Equal(1, hits[1].GetProperty("occurrence").GetInt32());
        Assert.Equal($"{user}:7:13", hits[1].GetProperty("key").GetString());

        // A match inside a rendered link destination is hidden, so only the visible occurrence survives.
        const string answer = "See [site](https://example.com) and example";
        int expected = answer.LastIndexOf("example", StringComparison.Ordinal);
        var visible = Assert.Single(WebBrowserSession.Search(runtime.Store, "example", chat, Token)
            .Select(hit => JsonSerializer.SerializeToElement(hit, JsonSerializerOptions.Web)));
        Assert.Equal(model, visible.GetProperty("messageId").GetString());
        Assert.Equal(expected, visible.GetProperty("start").GetInt32());
        Assert.Equal(expected + 7, visible.GetProperty("endExclusive").GetInt32());
        Assert.Equal(0, visible.GetProperty("occurrence").GetInt32());
        Assert.Equal($"{model}:{expected}:{expected + 7}", visible.GetProperty("key").GetString());
    }

    [Fact]
    public void SubagentScopeResolvesParentOwnerLikeCompose()
    {
        var child = new StoredConversation("child", "child", null, 1, 1,
            payload: new JsonObjectPayload("""{"origin":"subagent","parentConversationId":"parent"}"""));
        var scope = DesktopRuntime.SubagentScope(child);
        Assert.Equal("parent", scope.Parent);
        Assert.Equal("parent", scope.Owner);

        var root = new StoredConversation("root", "root", null, 1, 1);
        var own = DesktopRuntime.SubagentScope(root);
        Assert.Null(own.Parent);
        Assert.Equal("root", own.Owner);

        var orphan = new StoredConversation("orphan", "orphan", null, 1, 1,
            payload: new JsonObjectPayload("""{"origin":"subagent"}"""));
        var orphanScope = DesktopRuntime.SubagentScope(orphan);
        Assert.Null(orphanScope.Parent);
        Assert.Equal("orphan", orphanScope.Owner);
    }

    [Fact]
    public async Task ComposerControlsCarryComposeRawFieldsAndTierList()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string chat = await Import(runtime, """
            [{"uuid":"c","name":"Controls","chat_messages":[{"uuid":"u","sender":"human","text":"hi"}]}]
            """);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var socket = new BrowserSocket();
        var session = new WebBrowserSession(runtime, socket, "controls");
        var run = session.ServeAsync(timeout.Token);
        try
        {
            socket.Send(new { type = "open", seq = 1, conversationId = chat });
            var frame = await socket.Until("composer", timeout.Token);
            var controls = frame.GetProperty("controls");
            var selected = runtime.ReadChatThinking(chat);
            Assert.Equal(selected.Enabled, controls.GetProperty("thinkingEnabled").GetBoolean());
            Assert.Equal(selected.Effort, controls.GetProperty("thinkingLevel").GetString());
            Assert.Equal(selected.BudgetEnabled, controls.GetProperty("thinkingBudgetEnabled").GetBoolean());
            Assert.Equal(selected.BudgetTokens, controls.GetProperty("thinkingBudgetTokens").GetInt32());
            Assert.Equal(selected.ServiceTier, controls.GetProperty("openAiServiceTier").GetString());
            // No configured model means no capabilities, so the displayed thinking stays off.
            Assert.False(controls.GetProperty("thinkingAvailable").GetBoolean());
            Assert.False(controls.GetProperty("displayedThinkingEnabled").GetBoolean());
            Assert.Equal(selected.ServiceTier, controls.GetProperty("displayedServiceTier").GetString());
            Assert.Equal(runtime.EffectiveContextWindow(chat), controls.GetProperty("contextWindow").GetInt32());
            Assert.False(controls.GetProperty("isGemini").GetBoolean());
            Assert.Equal(DesktopThinkingOptions.ServiceTiers,
                controls.GetProperty("serviceTiers").EnumerateArray().Select(value => value.GetString()!).ToArray());

            // An official endpoint filters the tier list to the model's published rows.
            var pro = JsonSerializer.SerializeToElement(session.Controls(
                new OpenAiChatConfiguration(new Uri("https://api.openai.com/v1"), "gpt-5.2-pro",
                    protocol: ProviderProtocol.OpenAiResponses)), JsonSerializerOptions.Web);
            Assert.Equal(["auto", "default"],
                pro.GetProperty("serviceTiers").EnumerateArray().Select(value => value.GetString()!).ToArray());
            var relay = JsonSerializer.SerializeToElement(session.Controls(
                new OpenAiChatConfiguration(new Uri("https://relay.example/v1"), "gpt-5.2-pro",
                    protocol: ProviderProtocol.OpenAiChat)), JsonSerializerOptions.Web);
            Assert.Equal(DesktopThinkingOptions.ServiceTiers,
                relay.GetProperty("serviceTiers").EnumerateArray().Select(value => value.GetString()!).ToArray());
            // The shared client also supports Android's embedded models. Desktop never advertises them.
            foreach (var state in new[] { controls, pro, relay })
            {
                Assert.False(state.TryGetProperty("showLowContextMode", out _));
                Assert.False(state.TryGetProperty("lowContextModeEnabled", out _));
            }
        }
        finally { socket.End(); await run; }
    }

    private sealed class IdleSocket : WebSocket
    {
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactDeleteChecksTheDeliveredVersionUntilReopenOrReconnect(bool reconnect)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = runtime.Paths.Database, Pooling = false }.ToString());
        db.Open();
        using var write = db.CreateCommand();
        write.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
                VALUES('chat','Fixture',1,1,0,'{}');
            INSERT INTO runs VALUES('run','chat',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('user','chat',NULL,'run',0,NULL,0,4,1,NULL,'{"text":"user"}');
            INSERT INTO messages VALUES('compact_row','chat','user','run',1,NULL,1,4,2,NULL,'{"text":"first"}');
            """;
        write.ExecuteNonQuery();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var original = new BrowserSocket();
        using var replacement = new BrowserSocket();
        var page = original;
        var serving = new WebBrowserSession(runtime, page, "same-profile").ServeAsync(timeout.Token);
        async Task Open(int seq)
        {
            page.Send(new { type = "open", seq, conversationId = "chat" });
            await page.Until("composer", timeout.Token);
        }
        async Task<bool> Delete(int actionId, int seq)
        {
            page.Send(new { type = "delete", seq, actionId, messageId = "compact_row" });
            return (await page.Until("row_action", timeout.Token)).GetProperty("success").GetBoolean();
        }
        try
        {
            await Open(1);
            original.Send(new { type = "watch", messageIds = new[] { "compact_row" } });
            await original.Until("payload", timeout.Token);
            original.Send(new { type = "watch", messageIds = Array.Empty<string>() });
            // Simulate a committed edit before its invalidation reaches the socket.
            write.CommandText = """UPDATE messages SET payload='{"text":"replacement"}' WHERE id='compact_row'""";
            Assert.Equal(1, write.ExecuteNonQuery());
            Assert.False(await Delete(1, 1));
            Assert.Contains(runtime.Store.ReadSnapshot("chat")!.Messages, item => item.Id == "compact_row");
            if (reconnect)
            {
                original.End();
                await serving.WaitAsync(timeout.Token);
                page = replacement;
                serving = new WebBrowserSession(runtime, page, "same-profile").ServeAsync(timeout.Token);
            }
            // Legacy ID-only commands are still supported before this visit's first watch.
            int next = reconnect ? 1 : 2;
            await Open(next);
            Assert.True(await Delete(2, next));
            Assert.DoesNotContain(runtime.Store.ReadSnapshot("chat")!.Messages, item => item.Id == "compact_row");
        }
        finally
        {
            page.End();
            await serving.WaitAsync(timeout.Token);
        }
    }

    private sealed class BrowserSocket : WebSocket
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
