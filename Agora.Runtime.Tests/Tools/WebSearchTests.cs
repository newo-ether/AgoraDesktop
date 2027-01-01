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

    [Theory]
    [InlineData("", "{}", "searxng_url_required", 0)]
    [InlineData("not-a-url", "{}", "searxng_url_required", 0)]
    [InlineData("https://example.org/path?format=html", "{}", "searxng_url_required", 0)]
    [InlineData("https://example.org/path#fragment", "{}", "searxng_url_required", 0)]
    [InlineData("https://example.org", "{\"results\":[{\"url\":\"ok\",\"url\":\"secret\"}]}", "searxng_invalid_response", 1)]
    [InlineData("https://example.org", "<html>secret</html>", "searxng_invalid_response", 1)]
    [InlineData("https://example.org/search", "null", "searxng_invalid_response", 1)]
    [InlineData("https://example.org", "{}", "searxng_invalid_response", 1)]
    [InlineData("https://example.org", "{\"results\":{}}", "searxng_invalid_response", 1)]
    public async Task SearxngRejectsMissingAddressAndReportsNonJson(string url, string body, string reason, int expected)
    {
        int calls = 0;
        using var http = new HttpClient(new Fake((_, _) => { calls++; return body; }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(s => { s["webSearchProvider"] = "searxng"; s["webSearchBaseUrl"] = url; });
        var result = await Call(runtime.BuildTools("chat", Config, false), "web_search", new { query = "test" });
        Assert.Equal(expected, calls);
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal("search_error", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(reason, json.RootElement.GetProperty("reason").GetString());
        Assert.DoesNotContain("JsonReaderException", result.Content);
        Assert.DoesNotContain("secret", result.Content);
        var row = JsonSerializer.SerializeToElement(new { type = "tool", toolName = "web_search",
            toolArgs = "{\"query\":\"test\"}", toolResult = result.Content, toolState = "FAILED" });
        foreach (string language in "en zh zh-Hant es fr de ru pt-BR ja ko ar vi pl".Split(' '))
        {
            string expectedText = ToolStrings.Get(language, reason);
            if (language != "en") Assert.NotEqual(ToolStrings.Get("en", reason), expectedText);
            Assert.Equal(expectedText, ToolLabels.Summary(row, language));
            Assert.Equal(expectedText, ToolDetails.Project(row, language).GetProperty("body").GetProperty("text").GetString());
        }
    }
    private static Task<AgentToolResult> Call(AgentToolRegistry tools, string name, object args) =>
        tools.ExecuteAsync(new ProviderToolCall("call", "call", name, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);

    [Fact]
    public async Task AndroidProvidersAndChatOverridesAreIndependentOfNativeSearch()
    {
        using var http = new HttpClient(new Fake((_, _) => throw new InvalidOperationException()));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Assert.Equal(new[] { "duckduckgo", "brave", "kagi", "serper", "tavily", "exa", "deepseek", "searxng" }, DesktopRuntime.WebProviders);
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

    [Theory]
    [InlineData("{\"error\":{\"code\":-32602,\"message\":\"invalid params\"}}", "exa_parameters")]
    [InlineData("{\"id\":1,\"error\":{\"code\":-32001,\"message\":\"secret\"}}", "exa_rpc")]
    [InlineData("data: {\"id\":null,\"error\":{\"code\":-32602,\"message\":\"secret\"}}\n\n", "exa_parameters")]
    [InlineData("{\"id\":1,\"result\":{\"isError\":true,\"content\":[{\"text\":\"secret\"}]}}", "exa_tool")]
    [InlineData("{\"result\":{\"isError\":true,\"content\":[{\"text\":\"Rate limit exceeded. secret\"}]}}", "exa_rate_limit")]
    [InlineData("{\"result\":{\"content\":[{\"text\":\"Quota exceeded. secret\"}]}}", "exa_quota")]
    [InlineData("event: message\ndata: {\"id\":2,\"error\":{\"code\":-32602}}\n\n", "exa_missing_response")]
    [InlineData("data: {\"id\":1,broken\n\n", "exa_invalid_response")]
    [InlineData("{\"id\":1,\"result\":{\"content\":[{\"type\":\"image\"}]}}", "exa_invalid_response")]
    public async Task ExaReportsSafeCausesWithoutRetryingPermanentErrors(string payload, string reason)
    {
        int calls = 0;
        using var client = new HttpClient(new Fake((_, _) => { calls++; return payload; }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var result = await Call(runtime.BuildTools("c", Config, false), "web_search", new { query = "test" });
        Assert.True(result.IsError);
        Assert.Equal(1, calls);
        using var doc = JsonDocument.Parse(result.Content);
        var root = doc.RootElement;
        Assert.Equal("search_error", root.GetProperty("error").GetString());
        Assert.Equal(reason, root.GetProperty("reason").GetString());
        Assert.Contains("Exa", root.GetProperty("message").GetString());
        Assert.DoesNotContain("Exception", result.Content);
        Assert.DoesNotContain("secret", result.Content);
    }

    [Fact]
    public async Task ExaMatchesOurReplyBetweenOtherSseEvents()
    {
        const string events = ": ping\r\n\r\ndata: {\"params\":{\"id\":1}}\r\n\r\n" +
            "data: {\"id\":null,\"error\":{\"message\":\"unrelated\"}}\r\n\r\n" +
            "event: message\r\ndata: {\"id\":1,\r\ndata: \"result\":{\"content\":[{\"text\":\"Title: test\\nURL: https://example.org/\"}]}}\r\n\r\n" +
            "data: {\"id\":9,\"error\":{\"message\":\"unrelated\"}}\r\n\r\ndata: [DONE]\r\n\r\n";
        using var client = new HttpClient(new Fake((_, _) => events));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var result = await Call(runtime.BuildTools("c", Config, false), "web_search", new { query = "test" });
        Assert.False(result.IsError, result.Content);
        Assert.Contains("https://example.org/", result.Content);
        Assert.DoesNotContain("unrelated", result.Content);
    }

    [Fact]
    public async Task ExaTemporaryFailureRetriesAndAcceptsStructuredResult()
    {
        int calls = 0;
        using var client = new HttpClient(new Fake((_, _) => ++calls == 1
            ? """{"id":1,"result":{"isError":true,"content":[{"text":"service temporarily unavailable"}]}}"""
            : """{"id":1,"result":{"structuredContent":{"results":[{"url":"https://example.org/","title":"hit"}]}}}"""));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var result = await Call(runtime.BuildTools("c", Config, false), "web_search", new { query = "test" });
        Assert.Equal(2, calls);
        Assert.False(result.IsError, result.Content);
        Assert.Contains("https://example.org/", result.Content);
    }

    [Fact]
    public void ExaKeepsEmptySearchAndApiRejectionDistinct()
    {
        Assert.Empty(ExaResponse.Parse("""{"id":1,"result":{"content":[{"text":"No search results found"}]}}""", 3, true));
        var failure = Assert.Throws<SearchFailure>(() =>
            ExaResponse.Parse("""{"error":{"code":401,"message":"secret"}}""", 3, false));
        Assert.False(ToolHttpRetry.Transient(failure));
        Assert.Equal("exa_auth", failure.Code);
        Assert.DoesNotContain("secret", failure.Message);
    }

    [Fact]
    public async Task StandaloneDeepSeekUsesOnlyTheChosenKeyAcrossRestarts()
    {
        var paths = DesktopRuntimeTests.Paths();
        var vault = new MemoryProviderKeyVault();
        int requests = 0;
        string expected = "independent";
        bool reject = false;
        using var http = new HttpClient(new Fake((request, body) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.deepseek.com/v1/tools/search", request.RequestUri!.AbsoluteUri);
            Assert.True(request.Headers.Authorization?.ToString() == "Bearer " + expected);
            using var payload = JsonDocument.Parse(body);
            Assert.Equal("test", payload.RootElement.GetProperty("query").GetString());
            Assert.Equal(1, payload.RootElement.GetProperty("count").GetInt32());
            return reject ? """{"error":{"message":"private"},"results":[]}""" :
                """{"results":[{},{"url":" url ","summary":"brief","snippet":"sample"},{"url":"ignored"}]}""";
        }));
        async Task Search(DesktopRuntime runtime, string? error = null)
        {
            var result = await Call(runtime.BuildTools("chat", Config, false), "web_search", new { query = "test", num_results = 1 });
            using var json = JsonDocument.Parse(result.Content);
            Assert.DoesNotContain("private", result.Content);
            if (error != null) { Assert.Equal(error, json.RootElement.GetProperty("error").GetString()); return; }
            Assert.False(result.IsError);
            var row = Assert.Single(json.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal("brief", row.GetProperty("description").GetString());
            Assert.Equal("sample", row.GetProperty("snippet").GetString());
            Assert.Equal("url", row.GetProperty("url").GetString());
        }
        await using (var runtime = new DesktopRuntime(paths, http, providerVault: vault))
        {
            runtime.Settings.Update(root => root["webSearchProvider"] = "deepseek");
            Assert.False(runtime.SearchConfiguration.HasDeepSeekKey());
            await Search(runtime, "no_api_key");
            runtime.SaveWebKey("deepseek", "independent");
            runtime.CommitProviderKeys("DeepSeek",
                [new("one", "First", "unused"), new("two", "Second", "shared")], "two");
            Assert.True(runtime.SearchConfiguration.HasDeepSeekKey());
            await Search(runtime);
            using var stale = runtime.SearchConfiguration.OpenWebKey("deepseek")!;
            var toggle = runtime.Settings.WebSearch.UseDeepSeekKey;
            Assert.True(toggle.TryChange(toggle.Read()));
            Assert.False(stale.TrySave("ignored"));
            Assert.Null(runtime.SearchConfiguration.OpenWebKey("deepseek"));
            expected = "shared";
            await Search(runtime);
            runtime.Settings.Update(root => root["providerKeys"]!["DeepSeek"]!.AsObject().Remove("active"));
            await Search(runtime, "no_api_key");
            runtime.Settings.Update(root => root["providerKeys"]!["DeepSeek"]!["active"] = "two");
            runtime.Settings.Update(root => root["providerBaseUrls"] = new System.Text.Json.Nodes.JsonObject { ["DeepSeek"] = "https://relay.invalid" });
            await Search(runtime, "no_api_key");
            runtime.Settings.Update(root => root["providerBaseUrls"]!["DeepSeek"] = "https://api.deepseek.com/v1/");
            Assert.True(toggle.TryChange(toggle.Read()));
            expected = "independent";
            await Search(runtime);
            Assert.True(toggle.TryChange(toggle.Read()));
        }
        await using var next = new DesktopRuntime(paths, http, providerVault: vault);
        Assert.True(next.Settings.WebSearch.UseDeepSeekKey.Enabled);
        expected = "shared";
        await Search(next);
        reject = true;
        await Search(next, "search_error");
        next.SetProviderKey("DeepSeek", null);
        await Search(next, "no_api_key");
        Assert.Equal(5, requests);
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
