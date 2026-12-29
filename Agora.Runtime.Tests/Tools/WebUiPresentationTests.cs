using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiPresentationTests
{
    private const string Sample = """
        {"text":"FirstLast","segments":[{"type":"answer","content":"First"},
         {"type":"thought","content":"reason"},{"type":"tool","toolName":"read","toolResult":"output"},
         {"type":"answer","content":"Last"}]}
        """;

    private static StoredMessage Row(string id, string json, StoredMessageStatus status = StoredMessageStatus.Success) =>
        new(id, "chat", null, "run", 0, StoredMessageRole.Model, status, 1, payload: new JsonObjectPayload(json));

    [Theory]
    [InlineData("timeline", "card", 4)]
    [InlineData("timeline", "bottom_sheet", 4)]
    [InlineData("grouped_timeline", "card", 3)]
    [InlineData("grouped_timeline", "bottom_sheet", 0)]
    [InlineData("compact", "card", 3)]
    public async Task PreserveSegmentOrderAndDetailIdentity(string mode, string thinking, int count)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        if (mode == "compact")
            runtime.Settings.Update(settings => settings["toolCallDisplayMode"] = mode); // Legacy installation.
        else
            runtime.ConfigureAppearance(new(ToolDisplay: mode, ThinkingDisplay: thinking));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var message = JsonSerializer.SerializeToElement(session.Message(Row("m", Sample), false), JsonSerializerOptions.Web);
        var view = message.GetProperty("presentation");
        Assert.Equal(count != 0, view.GetProperty("useTimeline").GetBoolean());
        var blocks = view.GetProperty("blocks");
        Assert.Equal(count, blocks.GetArrayLength());
        if (count != 0)
        {
            Assert.Equal("First", blocks[0].GetProperty("text").GetProperty("markdown").GetString());
            Assert.Equal(5, blocks[count - 1].GetProperty("sourceStart").GetInt32());
            Assert.Equal("Last", blocks[count - 1].GetProperty("text").GetProperty("markdown").GetString());
        }
        if (count == 4)
        {
            Assert.Equal("FIRST", blocks[1].GetProperty("groupPosition").GetString());
            Assert.Equal("LAST", blocks[2].GetProperty("groupPosition").GetString());
        }
        var items = count == 4 ? default : (count == 0 ? view.GetProperty("thinkingCard") : blocks[1].GetProperty("group")).GetProperty("items");
        var thought = count == 4 ? blocks[1].GetProperty("item") : items[0];
        var tool = count == 4 ? blocks[2].GetProperty("item") : items[1];
        Assert.Equal("thought", thought.GetProperty("type").GetString());
        Assert.Equal("reason", thought.GetProperty("content").GetProperty("markdown").GetString());
        Assert.Equal(1, tool.GetProperty("detailIndex").GetInt32());
        // Android WebUI keeps segment content separate from the structured tool result.
        Assert.Equal("", tool.GetProperty("content").GetProperty("markdown").GetString());
        var body = tool.GetProperty("toolDetail").GetProperty("body");
        Assert.Equal("documents", body.GetProperty("type").GetString());
        Assert.Equal("output", body.GetProperty("values")[0].GetProperty("text").GetString());
    }

    private static JsonElement View(WebBrowserSession session, StoredMessage row, bool streaming = false) =>
        JsonSerializer.SerializeToElement(session.Message(row, streaming), JsonSerializerOptions.Web)
            .GetProperty("presentation");

    [Fact]
    public async Task ErrorAndStoppedMessagesProjectComposeTerminalPlacement()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureAppearance(new(ToolDisplay: "grouped_timeline", ThinkingDisplay: "card"));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");

        var bar = View(session, Row("answer_error",
            """{"text":"Done.","segments":[{"type":"answer","content":"Done."},{"type":"error","content":"Rate limited"}]}""",
            StoredMessageStatus.Error));
        Assert.Equal("Rate limited", bar.GetProperty("errorBarText").GetString());
        Assert.Equal(JsonValueKind.Null, bar.GetProperty("inlineTerminalText").ValueKind);
        Assert.False(bar.GetProperty("terminalFollowsCard").GetBoolean());
        Assert.False(bar.GetProperty("stoppedBar").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bar.GetProperty("compactDetailErrorText").ValueKind);

        var inline = View(session, Row("error_only",
            """{"segments":[{"type":"error","content":"Rate limited"}]}""", StoredMessageStatus.Error));
        Assert.Equal(JsonValueKind.Null, inline.GetProperty("errorBarText").ValueKind);
        Assert.Equal("Rate limited", inline.GetProperty("inlineTerminalText").GetString());
        Assert.False(inline.GetProperty("stoppedBar").GetBoolean());

        var stoppedInline = View(session, Row("stopped_thought",
            """{"segments":[{"type":"thought","content":"plan"}]}""", StoredMessageStatus.Stopped));
        Assert.Equal("Generation stopped", stoppedInline.GetProperty("inlineTerminalText").GetString());
        Assert.True(stoppedInline.GetProperty("terminalFollowsCard").GetBoolean());
        Assert.False(stoppedInline.GetProperty("stoppedBar").GetBoolean());

        var stoppedBar = View(session, Row("stopped_answer",
            """{"text":"Answer","segments":[{"type":"answer","content":"Answer"}]}""", StoredMessageStatus.Stopped));
        Assert.True(stoppedBar.GetProperty("stoppedBar").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stoppedBar.GetProperty("inlineTerminalText").ValueKind);

        var retryStopped = View(session, Row("compact_retry",
            """{"segments":[{"type":"error","content":"Service unavailable"}]}""", StoredMessageStatus.Stopped));
        Assert.Equal("Service unavailable", retryStopped.GetProperty("compactDetailErrorText").GetString());
        Assert.Equal("Service unavailable", retryStopped.GetProperty("inlineTerminalText").GetString());
        Assert.False(retryStopped.GetProperty("stoppedBar").GetBoolean());
    }

    [Fact]
    public async Task StreamingRetryDotAndTailKeepASingleOwner()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureAppearance(new(ToolDisplay: "grouped_timeline", ThinkingDisplay: "card"));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");

        var dot = View(session, Row("dot", """{"segments":[]}""", StoredMessageStatus.Sending), streaming: true);
        Assert.Equal("dot", dot.GetProperty("inlineActivity").GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, dot.GetProperty("inlineActivity").GetProperty("retryText").ValueKind);
        Assert.False(dot.GetProperty("answerTailVisible").GetBoolean());

        var retry = View(session, Row("retry",
            """{"segments":[],"retryAttempt":2,"retryMaximum":5}""", StoredMessageStatus.Sending), streaming: true);
        Assert.Equal("retry", retry.GetProperty("inlineActivity").GetProperty("kind").GetString());
        Assert.Equal("Retrying 2/5", retry.GetProperty("inlineActivity").GetProperty("retryText").GetString());
        Assert.False(retry.GetProperty("answerTailVisible").GetBoolean());

        var tail = View(session, Row("tail",
            """{"text":"Partial","segments":[{"type":"answer","content":"Partial"}]}""",
            StoredMessageStatus.Sending), streaming: true);
        Assert.Equal(JsonValueKind.Null, tail.GetProperty("inlineActivity").ValueKind);
        Assert.True(tail.GetProperty("answerTailVisible").GetBoolean());

        var retryTail = View(session, Row("retry_tail",
            """{"text":"Partial","segments":[{"type":"answer","content":"Partial"}],"retryAttempt":1,"retryMaximum":5}""",
            StoredMessageStatus.Sending), streaming: true);
        Assert.Equal("retry", retryTail.GetProperty("inlineActivity").GetProperty("kind").GetString());
        Assert.False(retryTail.GetProperty("answerTailVisible").GetBoolean());
    }

    [Fact]
    public async Task StreamingGroupAtTheEndIsLiveAndAutoExpands()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureAppearance(new(ToolDisplay: "grouped_timeline", ThinkingDisplay: "card"));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var view = View(session, Row("stream_group",
            """{"text":"Done.","segments":[{"type":"answer","content":"Done."},{"type":"thought","content":"plan"}]}""",
            StoredMessageStatus.Thinking), streaming: true);
        var blocks = view.GetProperty("blocks");
        Assert.Equal(2, blocks.GetArrayLength());
        Assert.False(blocks[0].GetProperty("streaming").GetBoolean());
        var group = blocks[1].GetProperty("group");
        Assert.True(group.GetProperty("autoExpansionActive").GetBoolean());
        Assert.True(group.GetProperty("precededByAnswer").GetBoolean());
        Assert.True(group.GetProperty("items")[0].GetProperty("streaming").GetBoolean());
    }

    [Fact]
    public async Task ImageBoundaryEndsItsGroupAndAppendsTheTextAsTheFinalAnswer()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureAppearance(new(ToolDisplay: "grouped_timeline", ThinkingDisplay: "card"));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var view = View(session, Row("image_boundary",
            """{"text":"Here it is.","segments":[{"type":"thought","content":"plan"},{"type":"tool","toolName":"generate_image"}]}"""));
        var blocks = view.GetProperty("blocks");
        Assert.Equal(2, blocks.GetArrayLength());
        var group = blocks[0].GetProperty("group");
        Assert.Equal(2, group.GetProperty("items").GetArrayLength());
        Assert.Equal(1, group.GetProperty("imageDetailIndex").GetInt32());
        Assert.Equal("Here it is.", blocks[1].GetProperty("text").GetProperty("markdown").GetString());
    }

    [Theory]
    [InlineData(StoredMessageStatus.Success, "payload")]
    [InlineData(StoredMessageStatus.Thinking, "streaming_patch")]
    public void EqualRecordHashDoesNotSuppressAChangedMessage(StoredMessageStatus status, string expected)
    {
        var feed = new BrowserMessageFeed();
        feed.Watch(JsonSerializer.SerializeToElement(new[] { "m" }));
        var run = new StoredRun("run", "chat", null, RunStatus.Active, 0, 1, 1);
        StoredMessage RowAt(long timestamp) =>
            new("m", "chat", null, "run", 0, StoredMessageRole.Model, status, timestamp);
        IEnumerable<object> Send(StoredMessage row)
        {
            var path = new BrowserMessagePath(new(new("chat", "Fixture", null, 1, 1), [run], [row], [], []));
            return feed.Frames(path, 1, (message, _) => new { id = message.Id, timestamp = message.Timestamp });
        }
        const long initial = 1_770_000_000_000;
        var original = RowAt(initial);
        // Int64.GetHashCode combines the high and low halves. Both records
        // are valid, but the browser must see the second timestamp.
        var changed = RowAt(initial ^ 0x0000000100000001L);
        Assert.NotEqual(original, changed);
        Assert.Equal(original.GetHashCode(), changed.GetHashCode());
        Assert.Single(Send(original));
        Assert.Empty(Send(original));
        using (var failed = Send(changed).GetEnumerator()) Assert.True(failed.MoveNext());
        var next = JsonSerializer.SerializeToElement(Assert.Single(Send(changed)));
        Assert.Equal(expected, next.GetProperty("type").GetString());
        Assert.Contains(changed.Timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture), next.GetRawText());
        Assert.Empty(Send(RowAt(changed.Timestamp)));
    }

    [Fact]
    public void WatchedHistoryDoesNotRetainTheTranscriptOrResendItAfterCollection()
    {
        var feed = new BrowserMessageFeed();
        feed.Watch(JsonSerializer.SerializeToElement(new[] { "m" }));
        var run = new StoredRun("run", "chat", null, RunStatus.Completed, 0, 1, 1,
            endedAt: 1, endReason: RunEndReason.ModelCompleted);
        StoredMessage Message(char value) => Row("m", JsonSerializer.Serialize(new { text = new string(value, 100_000) }));
        IEnumerable<object> Send(StoredMessage row)
        {
            var path = new BrowserMessagePath(new(new("chat", "Fixture", null, 1, 1), [run], [row], [], []));
            return feed.Frames(path, 1, (message, _) => new { id = message.Id, payload = message.Payload.Json });
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        WeakReference Publish(char value)
        {
            var input = Message(value);
            Assert.Single(Send(input));
            return new WeakReference(input.Payload.Json);
        }

        foreach (char value in "ab")
        {
            var original = Publish(value);
            GC.Collect();
            Assert.False(original.IsAlive);
            Assert.Empty(Send(Message(value)));
        }
    }

    [Fact]
    public void PatchBaseAdvancesOnlyAfterSuccessfulDeliveryAndClearsAtTheTerminalFrame()
    {
        var run = new StoredRun("run", "chat", null, RunStatus.Active, 0, 1, 1);
        BrowserMessagePath Page(string text, StoredMessageStatus state = StoredMessageStatus.Thinking)
        {
            var row = Row("answer", JsonSerializer.Serialize(new { text }), state);
            return new BrowserMessagePath(new(new("chat", "Fixture", null, 1, 1), [run], [row], [], []));
        }
        var feed = new BrowserMessageFeed();
        IEnumerable<object> Send(BrowserMessagePath page) =>
            feed.Frames(page, 4, (row, live) => new { row.Id, text = row.Payload.Element.GetProperty("text").GetString(), live });
        static string? Kind(object frame) => JsonSerializer.SerializeToElement(frame).GetProperty("type").GetString();

        var first = Page("start");
        Assert.Same(first.Entries(), first.Entries());
        // Dispose before the iterator is resumed, exactly as a failed socket send would.
        using (var interrupted = Send(first).GetEnumerator()) Assert.True(interrupted.MoveNext());
        Assert.Equal("streaming", Kind(Assert.Single(Send(first))));
        Assert.Empty(Send(first));
        var patch = JsonSerializer.SerializeToElement(Assert.Single(Send(Page("start more"))));
        Assert.Equal("streaming_patch", patch.GetProperty("type").GetString());
        Assert.Equal(" more", patch.GetProperty("patch").GetProperty("o").GetProperty("text").GetProperty("a").GetString());
        var terminal = Page("end", StoredMessageStatus.Success);
        Assert.Equal(["payload", "streaming"], Send(terminal).Select(Kind));
        Assert.Empty(Send(terminal));
        feed.Watch(JsonSerializer.SerializeToElement(new[] { "answer" }));
        Assert.Equal("payload", Kind(Assert.Single(Send(terminal))));
        Assert.Empty(Send(terminal));
        feed.InvalidateAppearance();
        Assert.Equal("payload", Kind(Assert.Single(Send(terminal))));
        Assert.Equal("streaming", Kind(Assert.Single(Send(first))));
    }

    [Fact]
    public void RecompactMatchesTheLastDeliveredSummaryUntilTheReplacementPayloadIsSent()
    {
        var feed = new BrowserMessageFeed();
        var old = Row("compact_id", "{}");
        var current = new StoredMessage(old.Id, "chat", null, "new-run", 0, old.Role, old.Status, 1);
        IEnumerable<object> Frames(StoredMessage row)
        {
            var run = new StoredRun(row.RunId, "chat", null, RunStatus.Completed, 0, 1, 1,
                endedAt: 1, endReason: RunEndReason.ModelCompleted);
            var page = new BrowserMessagePath(new(new("chat", "Fixture", null, 1, 1), [run], [row], [], []));
            return feed.Frames(page, 4, (item, _) => new { item.Id });
        }
        Assert.True(feed.MatchesCompact(old));
        feed.Watch(JsonSerializer.SerializeToElement(new[] { old.Id }));
        Assert.Single(Frames(old));
        Assert.True(feed.MatchesCompact(old));
        Assert.False(feed.MatchesCompact(current));
        feed.InvalidateAppearance();
        Assert.False(feed.MatchesCompact(current));
        Assert.Single(Frames(old));
        feed.Watch(JsonSerializer.SerializeToElement(Array.Empty<string>()));
        Assert.Empty(Frames(current));
        Assert.False(feed.MatchesCompact(current));
        Assert.True(feed.MatchesCompact(old));
        Assert.False(feed.MatchesCompact(Row(old.Id, """{"text":"different"}""")));
        Assert.True(new BrowserMessageFeed().MatchesCompact(current));
        feed.Watch(JsonSerializer.SerializeToElement(new[] { old.Id }));
        using (var interrupted = Frames(current).GetEnumerator()) Assert.True(interrupted.MoveNext());
        Assert.False(feed.MatchesCompact(current));
        Assert.Single(Frames(current));
        Assert.True(feed.MatchesCompact(current));
        Assert.False(feed.MatchesCompact(old));
    }

    [Fact]
    public void EmptyStreamingPatchDoesNotReplaceTheLastDeliveredSummary()
    {
        var feed = new BrowserMessageFeed();
        var old = Row("compact_id", "{}", StoredMessageStatus.Thinking);
        var current = Row("compact_id", """{"changed":true}""", StoredMessageStatus.Thinking);
        IEnumerable<object> Frames(StoredMessage row)
        {
            var run = new StoredRun(row.RunId, "chat", null, RunStatus.Active, 0, 1, 1);
            var page = new BrowserMessagePath(new(new("chat", "Fixture", null, 1, 1), [run], [row], [], []));
            return feed.Frames(page, 4, (item, _) => new { id = item.Id });
        }
        Assert.Single(Frames(old));
        Assert.Empty(Frames(current));
        Assert.True(feed.MatchesCompact(old));
        Assert.False(feed.MatchesCompact(current));
    }

    [Fact]
    public async Task CompactRequiresLiveRunAndExposesProviderError()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var row = Row("compact_id",
            """{"segments":[{"type":"error","content":"fixture failure"}]}""", StoredMessageStatus.Error);
        var message = JsonSerializer.SerializeToElement(session.Message(row, false), JsonSerializerOptions.Web);
        Assert.Equal("fixture failure", message.GetProperty("presentation").GetProperty("compactDetailErrorText").GetString());
        // Android falls back to the localized failed_to_generate copy when no error segment was persisted.
        var legacy = Row("compact_id", """{"statusDetail":"fixture failure"}""", StoredMessageStatus.Error);
        var fallback = JsonSerializer.SerializeToElement(session.Message(legacy, false), JsonSerializerOptions.Web);
        Assert.Equal("Generation failed", fallback.GetProperty("presentation").GetProperty("compactDetailErrorText").GetString());
        var run = new StoredRun("run", "chat", null, RunStatus.Active, 0, 1, 1);
        DurableGraphSnapshot Graph(StoredMessage current) => new(new("chat", "Fixture", null, 1, 1), [run], [current], [], []);
        Assert.False(new BrowserMessagePath(Graph(row)).Compacting);
        Assert.True(new BrowserMessagePath(Graph(Row("compact_id", "{}", StoredMessageStatus.Thinking))).Compacting);
        Assert.False(new BrowserMessagePath(Graph(Row("ordinary", "{}", StoredMessageStatus.Thinking))).Compacting);
    }

    [Fact]
    public async Task MessageCarriesModelDisplayAndComposerUsageProjection()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var model = new DesktopModelReference("OpenAI", "gpt-6.3-astra");
        runtime.SetProviderKey(model.Provider, "fixture");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SetModelAlias(model, "GPT 6.3 Astra", true);
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        StoredMessage Row(string? modelName, string json) => new("m", "chat", null, "run", 1,
            StoredMessageRole.Model, StoredMessageStatus.Success, 1, modelName, payload: new JsonObjectPayload(json));
        JsonElement Json(StoredMessage row) => JsonSerializer.SerializeToElement(session.Message(row, false), JsonSerializerOptions.Web);

        var message = Json(Row(model.Prefixed,
            """{"text":"answer","tokenCount":300,"inputTokenCount":200,"cachedInputTokenCount":50,"outputTokenCount":100,"generationDurationMs":2000}"""));
        Assert.Equal("GPT 6.3 Astra (OpenAI)", message.GetProperty("modelDisplay").GetString());
        var usage = message.GetProperty("usage");
        Assert.Equal(200, usage.GetProperty("input").GetInt64());
        Assert.Equal(50, usage.GetProperty("cachedInput").GetInt64());
        Assert.Equal(100, usage.GetProperty("output").GetInt64());
        Assert.Equal(50, usage.GetProperty("tokensPerSecond").GetDouble());

        // TokenUsage.fromPersisted: an all-zero usage is absent and an unknown cache split stays null.
        var empty = Json(Row(null, """{"text":"answer","tokenCount":0}"""));
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("modelDisplay").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("usage").ValueKind);
        var derived = Json(Row(null, """{"text":"answer","tokenCount":300,"outputTokenCount":100}"""));
        Assert.Equal(200, derived.GetProperty("usage").GetProperty("input").GetInt64());
        Assert.Equal(JsonValueKind.Null, derived.GetProperty("usage").GetProperty("cachedInput").ValueKind);
        Assert.Equal(JsonValueKind.Null, derived.GetProperty("usage").GetProperty("tokensPerSecond").ValueKind);
    }

    [Fact]
    public async Task UserAttachmentsFollowComposeOccurrenceAndFileIndexRules()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var payload = new JsonObjectPayload("""{"text":"hi","images":["C:\\x\\media\\a.png","C:\\x\\media\\b.png"],"attachmentMeta":"{\"items\":[{\"type\":\"image\",\"file_name\":\"a.png\",\"storage\":\"app_private\",\"image_index\":0},{\"type\":\"file\",\"file_name\":\"doc.txt\",\"storage\":\"app_private\",\"text_content\":\"hello\"},{\"type\":\"pdf\",\"file_name\":\"scan.pdf\",\"image_index\":1,\"page_count\":1,\"unavailable\":true}]}"}""");
        var row = new StoredMessage("u", "chat", null, "run", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
            payload: payload);
        var message = JsonSerializer.SerializeToElement(session.Message(row, false), JsonSerializerOptions.Web);
        var attachments = message.GetProperty("attachments");
        Assert.Equal(3, attachments.GetArrayLength());
        Assert.Equal(0, attachments[0].GetProperty("index").GetInt32());
        Assert.Equal("image", attachments[0].GetProperty("type").GetString());
        Assert.Equal("a.png", attachments[0].GetProperty("fileName").GetString());
        Assert.False(attachments[0].GetProperty("unavailable").GetBoolean());
        // A PDF row's unavailable flag never hides its pages; only the text file moves behind the images.
        Assert.Equal(1, attachments[1].GetProperty("index").GetInt32());
        Assert.Equal("pdf", attachments[1].GetProperty("type").GetString());
        Assert.Equal("scan.pdf", attachments[1].GetProperty("fileName").GetString());
        Assert.False(attachments[1].GetProperty("unavailable").GetBoolean());
        Assert.Equal(2, attachments[2].GetProperty("index").GetInt32());
        Assert.Equal("file", attachments[2].GetProperty("type").GetString());
        Assert.Equal("doc.txt", attachments[2].GetProperty("fileName").GetString());
        Assert.Equal("hello", attachments[2].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AutomaticUserSourceProjectsComposeShape()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        StoredMessage User(JsonObject payload) => new("u", "chat", null, "run", 0, StoredMessageRole.User,
            StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(payload.ToJsonString()));
        JsonElement Json(StoredMessage row) => JsonSerializer.SerializeToElement(session.Message(row, false), JsonSerializerOptions.Web);
        JsonObject Sourced(string text, string source) => new() { ["text"] = text, ["source"] = source };

        var ask = Json(User(Sourced("first\nchosen\n\nsecond\n(No answer)",
            MessageSource.Encode(MessageSource.AskUserAnswers(
                [new MessageSourceAskUser("first", "chosen"), new MessageSourceAskUser("second", null)]))!)));
        var source = ask.GetProperty("source");
        Assert.Equal("ask_user", source.GetProperty("kind").GetString());
        Assert.Equal("chosen", source.GetProperty("askUser")[0].GetProperty("answer").GetString());
        Assert.False(source.GetProperty("askUser")[1].TryGetProperty("answer", out _));
        Assert.False(source.TryGetProperty("subagentResult", out _));

        var task = Json(User(Sourced("run", MessageSource.Encode(MessageSource.Task)!)));
        Assert.Equal("task", task.GetProperty("source").GetProperty("kind").GetString());
        Assert.False(task.GetProperty("source").TryGetProperty("askUser", out _));

        // The completion snapshot rides the source; a legacy header still resolves against its receipt.
        var done = Json(User(Sourced("Subagent results:\n{}", MessageSource.Encode(new MessageSource(MessageSource.SubagentKind,
            SubagentResults: new Dictionary<string, string> { ["child-1"] = "r1" },
            SubagentResult: new MessageSourceSubagentResult("Child", "completed")))!)));
        var result = done.GetProperty("source").GetProperty("subagentResult");
        Assert.Equal("Child", result.GetProperty("name").GetString());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.False(result.TryGetProperty("errorText", out _));

        var legacy = Json(User(Sourced("Child (child-1) [failed]\nbody",
            MessageSource.Encode(new MessageSource(MessageSource.SubagentKind,
                SubagentResults: new Dictionary<string, string> { ["child-1"] = "r1" }))!)));
        Assert.Equal("failed", legacy.GetProperty("source").GetProperty("subagentResult").GetProperty("status").GetString());
        Assert.Equal("Child", legacy.GetProperty("source").GetProperty("subagentResult").GetProperty("name").GetString());

        // A child instruction has no result display; an ordinary or unreadable row carries no source.
        var instruction = Json(User(Sourced("work", MessageSource.Encode(MessageSource.Subagent)!)));
        Assert.Equal("subagent", instruction.GetProperty("source").GetProperty("kind").GetString());
        Assert.False(instruction.GetProperty("source").TryGetProperty("subagentResult", out _));
        Assert.Equal(JsonValueKind.Null, Json(User(new JsonObject { ["text"] = "hi" })).GetProperty("source").ValueKind);
        Assert.Equal(JsonValueKind.Null, Json(User(new JsonObject { ["text"] = "hi", ["source"] = "not json" })).GetProperty("source").ValueKind);
    }

    [Fact]
    public void ShareTextFollowsComposeFormatShareText()
    {
        StoredMessage User(string json) => new("u", "chat", null, "run", 0, StoredMessageRole.User,
            StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(json));
        StoredMessage Model(string id, string json, StoredMessageStatus status = StoredMessageStatus.Success) =>
            new(id, "chat", null, "run", 1, StoredMessageRole.Model, status, 1, payload: new JsonObjectPayload(json));
        var rows = new[]
        {
            User("""{"text":"hello","images":["p1","p2"],"attachmentMeta":"{\"items\":[{\"type\":\"image\",\"file_name\":\"a.png\"},{\"type\":\"file\",\"file_name\":\"doc.txt\"}]}"}"""),
            new StoredMessage("tool_1", "chat", null, "run", 2, StoredMessageRole.Model, StoredMessageStatus.Success, 1,
                payload: new JsonObjectPayload("""{"text":"synthetic tool row"}""")),
            Model("m1", """
                {"text":"fallback text","segments":[{"type":"answer","content":" first "},{"type":"thought","content":"secret"},
                 {"type":"transcription","content":"transcript"},{"type":"answer","content":"last"}]}
                """),
            Model("m2", """{"text":"only text","segments":[{"type":"thought","content":"plan"}]}"""),
            new StoredMessage("e1", "chat", null, "run", 5, StoredMessageRole.Error, StoredMessageStatus.Error, 1,
                payload: new JsonObjectPayload("""{"text":"broken"}"""))
        };
        Assert.Equal(
            "# Title\n\n## User\n\nhello\n\nAttachments: a.png, doc.txt\nImages: 2\n\n## Assistant\n\nfirst\n\n" +
            "## Transcription\n\ntranscript\n\n## Assistant\n\nlast\n\n## Assistant\n\nonly text\n\n## Error\n\nbroken",
            DesktopRuntime.FormatShareText(" Title ", rows));
        Assert.Equal("## User\n\nplain", DesktopRuntime.FormatShareText(" ", [User("""{"text":" plain "}""")]));
    }
}
