using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebSearchTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly OpenAiChatConfiguration Config = new(new Uri("https://example.invalid/v1/chat/completions"), "model", "model-secret");
    private static Task<AgentToolResult> Call(AgentToolRegistry tools, string name, object args) =>
        tools.ExecuteAsync(new ProviderToolCall("call", "call", name, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);

    [Fact]
    public async Task AndroidProvidersAndChatOverridesAreIndependentOfNativeSearch()
    {
        using var http = new HttpClient(new Fake((_, _) => throw new InvalidOperationException()));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Assert.Equal(new[] { "duckduckgo", "brave", "kagi", "serper", "tavily", "exa", "searxng" }, DesktopRuntime.WebProviders);
        Assert.Equal("exa", runtime.WebSearchProvider);
        runtime.Settings.Update(s => s["webSearchProvider"] = "OpenAI");
        Assert.Equal("exa", runtime.WebSearchProvider);
        runtime.Settings.Update(s => s["webSearchProvider"] = "BrAVE");
        Assert.Equal("brave", runtime.WebSearchProvider);
        var tools = runtime.BuildTools("chat", Config, false);
        var missing = await Call(tools, "web_search", new { query = "test" });
        Assert.True(missing.IsError);
        Assert.Contains("no_api_key", missing.Content);
        await runtime.SetChatToolGroupAsync("chat", "web", false);
        Assert.DoesNotContain(runtime.BuildTools("chat", Config, false).Entries, t => t.Name is "web_search" or "web_fetch");
        Assert.Contains(runtime.BuildTools("other", Config, false).Entries, t => t.Name == "web_search");
        Assert.Contains("disabled", (await Call(tools, "web_search", new { query = "test" })).Content);
        await runtime.SetChatToolGroupAsync("chat", "web", true);
        runtime.Settings.Update(s => s["webSearchEnabled"] = false);
        Assert.False(runtime.ChatSwitch("chat", "webSearchEnabled"));
        Assert.DoesNotContain(runtime.BuildTools("chat", Config, false).Entries, t => t.Name is "web_search" or "web_fetch");
        Assert.Contains("disabled", (await Call(tools, "web_search", new { query = "test" })).Content);
    }

    [Theory]
    [InlineData("duckduckgo", "lite.duckduckgo.com", false)]
    [InlineData("brave", "api.search.brave.com", true)]
    [InlineData("kagi", "kagi.com", true)]
    [InlineData("serper", "google.serper.dev", true)]
    [InlineData("tavily", "api.tavily.com", true)]
    [InlineData("searxng", "example.org", false)]
    [InlineData("exa", "api.exa.ai", true)]
    [InlineData("exa", "mcp.exa.ai", false)]
    public async Task AllProvidersNormalizeResultsAndBoundRequestedCount(string provider, string host, bool keyed)
    {
        string? sent = null;
        using var http = new HttpClient(new Fake((request, content) =>
        {
            sent = request + content;
            var item = new { title = "First result", url = "https://example.org/", link = "https://example.org/",
                snippet = "excerpt", content = "excerpt", highlights = new[] { "excerpt" } };
            var hits = new[] { item, item };
            return provider switch
            {
                "duckduckgo" => "<a class='result-link' href='//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.org%2F'>First result</a><table><tr><td class='result-snippet'>excerpt</td></tr></table>",
                "exa" when !keyed => "event: message\ndata: " + JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1,
                    result = new { content = new[] { new { text = "Note: test\n\nTitle: First result\nURL: https://example.org/\nHighlights:\nexcerpt" } } } }) + "\n\n",
                "serper" => JsonSerializer.Serialize(new { organic = hits }),
                "kagi" => JsonSerializer.Serialize(new { data = new { search = hits } }),
                "brave" => JsonSerializer.Serialize(new { web = new { results = hits } }),
                _ => JsonSerializer.Serialize(new { results = hits, answer = "answer" })
            };
        }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(s => { s["webSearchProvider"] = provider; s["webSearchNumResults"] = 1; s["webSearchBaseUrl"] = "https://example.org"; });
        if (keyed) runtime.SaveWebKey(provider, "synthetic-key");
        var registry = runtime.BuildTools("c", Config, false);
        var result = await Call(registry, "web_search", new { query = "test", num_results = 10 });
        Assert.False(result.IsError, result.Content);
        Assert.Contains(host, sent);
        Assert.DoesNotContain("model-secret", sent);
        Assert.Equal(keyed, sent!.Contains("synthetic-key"));
        Assert.DoesNotContain("synthetic-key", runtime.Settings.Read().Json);
        Assert.DoesNotContain("synthetic-key", registry.Definitions().ToJsonString());
        using var doc = JsonDocument.Parse(result.Content);
        var hit = Assert.Single(doc.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("https://example.org/", hit.GetProperty("url").GetString());
        Assert.Contains("excerpt", hit.GetRawText());
        if (provider == "tavily") Assert.Equal("answer", doc.RootElement.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task FetchStripsBoilerplateBeforeTruncatingAndRejectsLocalAddresses()
    {
        int calls = 0;
        using var http = new HttpClient(new Fake((_, _) =>
        {
            calls++;
            return "<head><title>private</title></head><nav>menu</nav><script>script</script><p>A &amp; B</p><p>extra</p>";
        }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var tools = runtime.BuildTools("c", Config, false);
        var result = await Call(tools, "web_fetch", new { url = "https://example.org", maxChars = 5 });
        using var doc = JsonDocument.Parse(result.Content);
        Assert.Equal("A & B", doc.RootElement.GetProperty("text").GetString());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        foreach (string url in new[] { "file:///secret", "http://127.0.0.1", "http://[::1]/", "http://169.254.169.254", "http://192.168.0.1" })
            Assert.True((await Call(tools, "web_fetch", new { url })).IsError);
        Assert.Equal(1, calls);
    }

    private sealed class Fake(Func<HttpRequestMessage, string, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK) { Content = new StringContent(reply(request, body), Encoding.UTF8) };
        }
    }
}
