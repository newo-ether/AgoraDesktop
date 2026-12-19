using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DeepSeekSearchTests
{
    private static readonly Uri Endpoint = new("https://api.deepseek.com/chat/completions");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServerEventsRemainDisplayOnlyAndReplayOnlyAtMatchingEndpoint()
    {
        var recorder = new Handler();
        using var http = new HttpClient(recorder);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = new OpenAiChatConfiguration(Endpoint, "deepseek-flash");
        await runtime.SetChatSwitchAsync("c", "openAiWebSearchEnabled", true);
        await runtime.SetChatSwitchAsync("c", "thinkingEnabled", true);
        async Task Send(string text)
        {
            var run = await runtime.SendAsync("c", text, config, token: Token);
            var outcome = await run!.Completion.WaitAsync(Token);
            Assert.Null(outcome.Error);
            Assert.Equal(RunStatus.Completed, outcome.Status);
        }
        await Send("first");
        Assert.Single(recorder.Bodies);
        Assert.Contains("deepseek_web_search", recorder.Bodies[0]);
        var snapshot = runtime.Store.ReadSnapshot("c")!;
        var reply = Assert.Single(snapshot.Messages, m => m.Role == StoredMessageRole.Model);
        var payload = reply.Payload.Element;
        var search = Assert.Single(payload.GetProperty("segments").EnumerateArray(), s => s.GetProperty("type").GetString() == "hosted_tool");
        Assert.Equal("completed", search.GetProperty("toolState").GetString());
        Assert.Equal("deepseek_search", search.GetProperty("toolName").GetString());
        Assert.Contains("example.org", search.GetProperty("content").GetString());
        Assert.DoesNotContain("javascript", search.GetProperty("content").GetString());
        var citation = Assert.Single(Assert.Single(CitationSegments.Read(payload)).AnchorsOrEmpty);
        Assert.Equal(2, citation.StartIndex);
        Assert.Equal(5, citation.EndIndex);
        Assert.Single(payload.GetProperty("segments").EnumerateArray(), s => s.GetProperty("type").GetString() == "citation");
        await Send("more");
        using var next = JsonDocument.Parse(recorder.Bodies[1]);
        var assistant = next.RootElement.GetProperty("messages").EnumerateArray().First(m => m.GetProperty("role").GetString() == "assistant");
        Assert.Single(assistant.GetProperty("server_tool_calls").EnumerateArray());
        Assert.DoesNotContain("citedText", assistant.GetRawText());
        Assert.Equal("tail", assistant.GetProperty("reasoning_content").GetString());
        var relay = await OpenAiChatContext.CompileAsync(snapshot, reply.Id, new(new Uri("https://other.invalid/v1/chat/completions"),
            "deepseek-flash"), Token);
        Assert.DoesNotContain("server_tool_calls", relay.Payload.GetRawText());
        await runtime.SetChatSwitchAsync("c", "thinkingEnabled", false);
        await Send("again");
        using var disabled = JsonDocument.Parse(recorder.Bodies[2]);
        Assert.DoesNotContain("deepseek_web_search", disabled.RootElement.GetProperty("tools").GetRawText());
        Assert.Equal("disabled", disabled.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.True(runtime.ChatSwitch("c", "openAiWebSearchEnabled"));
    }

    [Fact]
    public void FinalPayloadRejectsMixedToolsWithoutThinking()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            model = "deepseek-flash", stream = true,
            messages = new[] { new { role = "user", content = "test" } },
            tools = new object[] { new { type = "deepseek_web_search" }, new { type = "function", function = new { name = "echo" } } }
        });
        Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, payload));
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            var call = new { type = "deepseek_web_search", id = "server", action = new { queries = new[] { "query" } },
                sources = new[] { new { url = "https://example.org" }, new { url = "javascript:alert(1)" } } };
            static string Frame(object choice) => "data: " + JsonSerializer.Serialize(new { choices = new[] { choice } }) + "\n\n";
            var body = Bodies.Count == 1 ?
                Frame(new { delta = new { reasoning_content = "step" }, server_tool_event = new { type = "step_reasoning_done" } }) +
                Frame(new { server_tool_event = new { type = "call_started", call } }) +
                Frame(new { server_tool_event = new { type = "call_completed", call } }) +
                Frame(new { delta = new { reasoning_content = "tail", content = "😀abc",
                    server_tool_calls = new[] { new { calls = new[] { call } } },
                    annotations = new[] { new { type = "url_citation", url_citation = new { url = "https://example.org", start_index = 1, end_index = 4 } } } },
                    finish_reason = "stop" }) :
                Frame(new { delta = new { content = "done" }, finish_reason = "stop" });
            return new(HttpStatusCode.OK) { Content = new StringContent(body + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
