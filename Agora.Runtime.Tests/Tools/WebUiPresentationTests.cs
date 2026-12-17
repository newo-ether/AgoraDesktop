using System.Net.WebSockets;
using System.Text.Json;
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
    [InlineData("compact", "card", 0)]
    public async Task PreserveSegmentOrderAndDetailIdentity(string mode, string thinking, int count)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureAppearance(new(ToolDisplay: mode, ThinkingDisplay: thinking));
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var message = JsonSerializer.SerializeToElement(session.Message(Row("m", Sample)), JsonSerializerOptions.Web);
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

    [Fact]
    public async Task CompactRequiresLiveRunAndExposesProviderError()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new ClientWebSocket();
        var session = new WebBrowserSession(runtime, socket, "fixture");
        var row = Row("compact_id", """{"statusDetail":"fixture failure"}""", StoredMessageStatus.Error);
        var message = JsonSerializer.SerializeToElement(session.Message(row), JsonSerializerOptions.Web);
        Assert.Equal("fixture failure", message.GetProperty("presentation").GetProperty("compactDetailErrorText").GetString());
        var run = new StoredRun("run", "chat", null, RunStatus.Active, 0, 1, 1);
        DurableGraphSnapshot Graph(StoredMessage current) => new(new("chat", "Fixture", null, 1, 1), [run], [current], [], []);
        Assert.False(WebBrowserSession.IsCompacting(Graph(row)));
        Assert.True(WebBrowserSession.IsCompacting(Graph(Row("compact_id", "{}", StoredMessageStatus.Thinking))));
        Assert.False(WebBrowserSession.IsCompacting(Graph(Row("ordinary", "{}", StoredMessageStatus.Thinking))));
    }
}
