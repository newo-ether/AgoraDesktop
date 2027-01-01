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

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, false)]
    public async Task FreshAndSwitchedRequestsKeepSearchToolsIndependent(
        bool web, bool thinking, bool hosted, bool onlyHosted)
    {
        var recorder = new Handler(plain: true);
        using var http = new HttpClient(recorder);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = new OpenAiChatConfiguration(Endpoint, "deepseek-flash");
        const string id = "fresh";
        runtime.Settings.Update(s => { s["webSearchEnabled"] = web; s["webSearchProvider"] = "exa"; });
        if (onlyHosted)
            foreach (var group in runtime.ChatTools(id, config).Where(g => g.Enabled && g.Id != "web"))
                await runtime.SetChatToolGroupAsync(id, group.Id, false);
        await runtime.SetChatSwitchAsync(id, "openAiWebSearchEnabled", hosted);
        await runtime.SetChatSwitchAsync(id, "thinkingEnabled", thinking);

        async Task Send(bool expectWeb, bool expectThinking, bool expectHosted)
        {
            var registry = runtime.BuildTools(id, config, false);
            Assert.Equal(expectHosted, registry.Hosted.Count != 0);
            Assert.Equal(expectWeb, registry.Entries.Any(t => t.Name == "web_search"));
            var count = recorder.Bodies.Count;
            var run = await runtime.SendAsync(id, "look this up", config, token: Token);
            Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
            Assert.Equal(count + 1, recorder.Bodies.Count);
            using var doc = JsonDocument.Parse(recorder.Bodies.Last());
            var body = doc.RootElement;
            Assert.Equal(expectThinking ? "enabled" : "disabled", body.GetProperty("thinking").GetProperty("type").GetString());
            JsonElement[] tools = body.TryGetProperty("tools", out var list) ? list.EnumerateArray().ToArray() : [];
            var server = tools.Where(t => t.GetProperty("type").GetString() == "deepseek_web_search").ToArray();
            Assert.Equal(expectHosted ? 1 : 0, server.Length);
            if (expectHosted) Assert.Single(server[0].EnumerateObject());
            string[] local = tools.Where(t => t.GetProperty("type").GetString() == "function")
                .Select(t => t.GetProperty("function").GetProperty("name").GetString()!).ToArray();
            Assert.Equal(expectWeb, local.Contains("web_search"));
            Assert.Equal(expectWeb, local.Contains("web_fetch"));
            Assert.Equal(!onlyHosted, local.Any(name => name is not ("web_search" or "web_fetch")));
            // Even with the tool declared, an ordinary answer must not invent a server call.
            Assert.DoesNotContain(runtime.Store.ReadSnapshot(id)!.Messages, m => m.Payload.Json.Contains("hosted_tool"));
        }

        await Send(web, thinking, thinking && hosted);
        runtime.Settings.Update(s => { s["webSearchEnabled"] = true; s["webSearchProvider"] = "searxng"; });
        await Send(true, thinking, thinking && hosted);
        await runtime.SetChatToolGroupAsync(id, "web", false);
        await runtime.SetChatSwitchAsync(id, "thinkingEnabled", true);
        await Send(false, true, hosted);
        await runtime.SetChatSwitchAsync(id, "openAiWebSearchEnabled", !hosted);
        await Send(false, true, !hosted);
    }

    [Fact]
    public async Task NewChatInheritsGlobalSearchWithoutLeakingPreviousChatOverrides()
    {
        var recorder = new Handler(plain: true);
        using var http = new HttpClient(recorder);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = new OpenAiChatConfiguration(Endpoint, "deepseek-flash");
        runtime.Settings.Update(s =>
        {
            s["webSearchEnabled"] = false;
            s["openAiWebSearchEnabled"] = true;
            s["thinkingEnabled"] = true;
        });
        async Task Send(string id, bool hosted)
        {
            var run = await runtime.SendAsync(id, "test", config, token: Token);
            Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
            using var request = JsonDocument.Parse(recorder.Bodies.Last());
            var tools = request.RootElement.GetProperty("tools").EnumerateArray().ToArray();
            Assert.Equal(hosted, tools.Any(tool => tool.GetProperty("type").GetString() == "deepseek_web_search"));
            Assert.DoesNotContain(tools, tool => tool.TryGetProperty("function", out var fn) &&
                fn.GetProperty("name").GetString() is "web_search" or "web_fetch");
        }
        await Send("first", true);
        await runtime.SetChatSwitchAsync("first", "openAiWebSearchEnabled", false);
        await Send("first", false);
        await Send("second", true);
        Assert.Equal(3, recorder.Bodies.Count);
    }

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
    public void StandaloneHostedPayloadIsValidWithoutThinking()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            model = "deepseek-flash", stream = true, thinking = new { type = "disabled" },
            messages = new[] { new { role = "user", content = "test" } },
            tools = new[] { new { type = "deepseek_web_search" } }
        });
        Assert.True(new OpenAiChatRequest(Endpoint, payload).HasDeepSeekSearch);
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

    private sealed class Handler(bool plain = false) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            var call = new { type = "deepseek_web_search", id = "server", action = new { queries = new[] { "query" } },
                sources = new[] { new { url = "https://example.org" }, new { url = "javascript:alert(1)" } } };
            static string Frame(object choice) => "data: " + JsonSerializer.Serialize(new { choices = new[] { choice } }) + "\n\n";
            var body = !plain && Bodies.Count == 1 ?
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
