using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests.ToolPresentation;

public sealed class RemoteCardsTests
{
    private static JsonElement Call(string args, object? result = null, string? stored = null, string? state = null) =>
        JsonSerializer.SerializeToElement(new
        {
            type = "tool", toolName = "remote_call_tool", toolArgs = args,
            toolResult = result, toolDisplayName = stored, toolState = state
        });

    [Fact]
    public void OnlyCompleteTopLevelNamesSelectBundledRemoteTitles()
    {
        string Title(string prefix) => ToolCards.Title(Call(prefix), "zh");
        Assert.Equal("使用远程工具", Title("{\"name\":\"read_messages"));
        Assert.Equal("使用远程工具", Title("{\"arguments\":{\"name\":\"read_messages\"},\"name\":\"unknown\"}"));
        Assert.Equal("读取远程消息", Title("{\"name\":\"read\\u005fmessages\""));
        Assert.Equal("使用远程工具", Title("{\"name\":\"read_messages\",\"name\":\"stop_turn\"}"));
        var late = "{\"arguments\":{\"text\":\"" + new string('x', 5000) + "\"},\"name\":\"read_messages\"}";
        Assert.Equal("使用远程工具", Title(late));
        Assert.Equal("读取远程消息", ToolCards.Title(Call(late, "done"), "zh"));
        var active = Call("{\"name\":\"read_messages\"");
        Assert.Equal("正在读取远程消息…", ToolLabels.Summary(active, "zh"));
        var search = JsonSerializer.SerializeToElement(new { type = "tool", toolName = "remote_search_tools" });
        Assert.Equal("查找远程工具", ToolCards.Title(search, "zh"));
    }

    [Fact]
    public void BrowserAndNativeHistoryUseTheSameActionsAndReasonsAcrossLanguages()
    {
        foreach (var language in "en zh zh-Hant es fr de ru pt-BR ja ko ar vi pl".Split(' '))
        {
            foreach (var id in RemoteCards.Actions)
            {
                var row = Call("{}", stored: id);
                var title = ToolCards.Title(row, language);
                Assert.Equal(ToolStrings.Get(language, "remote_card_" + id), title);
                Assert.NotEqual(title, ToolLabels.Summary(row, language));
                if (language != "en") Assert.NotEqual(ToolCards.Title(row, "en"), title);
            }
            foreach (var code in RemoteCards.Codes)
            {
                var error = new { ok = false, error = new { code, message = "Remote: " + code.Replace('_', ' ') + ".", next = "none" } };
                var row = Call("{}", error, "read_messages");
                var summary = ToolLabels.Summary(row, language);
                Assert.Equal("FAILED", ToolLabels.State(row));
                Assert.Equal(ToolStrings.Get(language, "remote_card_error_" + code), summary);
                var body = ToolDetails.Project(row, language).GetProperty("body").GetProperty("text").GetString();
                Assert.Contains(code, body);
                Assert.Contains(summary, body);
                if (language != "en") Assert.NotEqual(ToolLabels.Summary(row, "en"), summary);
                if (language == "zh" && code == "not_authorized") Assert.Equal("未获远程访问授权", summary);
            }
        }
    }

    [Fact]
    public void CountsAndOutcomesUseOnlyEnvelopeEvidence()
    {
        string Summary(string id, object data) => ToolLabels.Summary(Call("{}", new { ok = true, data }, id), "zh");
        var messages = new object[] { new { error = "private" }, new { text = "secret" } };
        Assert.Equal("已读取 2 条远程消息", Summary("read_messages", new { items = messages }));
        Assert.Equal("本页没有消息", Summary("read_messages", new { items = Array.Empty<string>(), next_cursor = "opaque" }));
        Assert.Contains("未知", Summary("read_messages", new { }));
        Assert.Equal("操作待处理", Summary("get_operation", new { action = "stop_turn", status = "pending" }));
        Assert.Equal("消息已提交", Summary("send_message", new { status = "submitted" }));
        Assert.Equal("消息已送达", Summary("get_operation", new { action = "send_message", status = "delivered" }));
        Assert.Equal("已请求停止", Summary("stop_turn", new { status = "stop_requested" }));
        Assert.Equal("已停止生成", Summary("stop_turn", new { status = "stopped" }));
        var stale = new { ok = false, error = new { code = "stale_target", next = "refresh" } };
        Assert.Contains("刷新", ToolLabels.Summary(Call("{}", stale, "get_conversation"), "zh"));
        Assert.Contains("取消", ToolLabels.Summary(Call("{}", stale, "get_conversation", "stopped"), "zh"));
        Assert.Equal("Old error", ToolLabels.Summary(Call("{}", new { error = "old_error" }, "read_messages"), "en"));
        var failure = new { ok = false, error = new { code = "new_code", message = "Bearer private" } };
        Assert.Equal("New code", ToolLabels.Summary(Call("{}", failure, "send_message"), "en"));
        Assert.Contains("未知", ToolLabels.Summary(Call("{}", "malformed", "read_messages"), "zh"));
    }
}
