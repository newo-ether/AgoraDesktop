using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpRuntimeTests
{
    [Fact]
    public async Task ActualHttpInitializationPaginationAndToolContinuationShareOneSession()
    {
        LoopbackProviderServer? mcp = null;
        var methods = new List<string>();
        var headers = new List<IReadOnlyDictionary<string, string>>();
        await using var owned = mcp = new LoopbackProviderServer(async (stream, token) =>
        {
            var request = await mcp!.NextRequestAsync(token);
            headers.Add(request.Headers);
            using var body = JsonDocument.Parse(request.Body);
            string method = body.RootElement.GetProperty("method").GetString()!;
            methods.Add(method);
            if (method == "notifications/initialized") { await LoopbackProviderServer.HeadersAsync(stream, token, 202); return; }
            long id = body.RootElement.GetProperty("id").GetInt64();
            object result = method switch
            {
                "initialize" => new { protocolVersion = "2025-11-25", capabilities = new { tools = new { } } },
                "tools/list" when !body.RootElement.GetProperty("params").TryGetProperty("cursor", out _) => new { tools = new[] {
                    new { name = "echo.remote", description = "Synthetic MCP echo", inputSchema = new { type = "object", properties = new { value = new { type = "string" } } } } }, nextCursor = "page2" },
                "tools/list" => new { tools = Array.Empty<object>() },
                "tools/call" => new { content = new[] { new { type = "text", text = "mcp returned " + body.RootElement.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString() } }, structuredContent = new { preserved = true } },
                _ => throw new InvalidOperationException("Unexpected method")
            };
            await LoopbackProviderServer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nMcp-Session-Id: synthetic-session\r\nConnection: close\r\n\r\n" +
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }), token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await runtime.SaveMcpAsync(new("synthetic", "Local MCP", mcp.Endpoint, enabled: true), TestContext.Current.CancellationToken);
        Assert.Equal("connected", Assert.Single(runtime.Mcp.Snapshots).Status);
        var tool = Assert.Single(runtime.Mcp.Tools);
        Assert.Equal(McpRegistry.PublicName("synthetic", "echo.remote"), tool.Name);
        int count = 0;
        await using var provider = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var response = Interlocked.Increment(ref count) == 1 ? JsonSerializer.Serialize(new { choices = new[] { new {
                delta = new { tool_calls = new[] { new { index = 0, id = "remote_call", function = new { name = "mcp_call_tool", arguments = JsonSerializer.Serialize(new { tool_id = tool.Name, arguments = new { value = "answer" } }) } } } }, finish_reason = "tool_calls" } } }) :
                "{\"choices\":[{\"delta\":{\"content\":\"mcp round complete\"},\"finish_reason\":\"stop\"}]}";
            await LoopbackProviderServer.WriteAsync(stream, "data: " + response + "\n\ndata: [DONE]\n\n", token);
        });
        var run = await runtime.SendAsync("c", "call MCP", new(provider.Endpoint, "model"), token: TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Status);
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list", "tools/list", "tools/call" }, methods);
        Assert.False(headers[0].ContainsKey("Mcp-Session-Id"));
        Assert.All(headers.Skip(1), h => Assert.Equal("synthetic-session", h["Mcp-Session-Id"]));
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Payload.Json.Contains("mcp returned answer"));
        await runtime.SaveMcpAsync(new("synthetic", "Local MCP", mcp.Endpoint), TestContext.Current.CancellationToken);
        Assert.Empty(runtime.Mcp.Tools);
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row =>
            row.Payload.Json.Contains("toolDisplayName") && row.Payload.Json.Contains("echo.remote") && row.Payload.Json.Contains("Local MCP"));
        using var args = JsonDocument.Parse("{}");
        Assert.True((await tool.ExecuteAsync(args.RootElement, TestContext.Current.CancellationToken)).IsError);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("version")]
    [InlineData("cursor")]
    public async Task InvalidServerCannotPublishTools(string scenario)
    {
        using var http = new HttpClient(new RpcHandler(root =>
        {
            var method = root.GetProperty("method").GetString();
            if (method == "notifications/initialized") return null;
            var id = root.GetProperty("id").GetInt64();
            object result = method == "initialize" ? new { protocolVersion = scenario == "version" ? "unknown" : "2025-11-25" } :
                new { tools = Array.Empty<object>(), nextCursor = "repeated" };
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = scenario == "id" ? id + 1 : id, result });
        }));
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(new("s", "Synthetic", new Uri("http://127.0.0.1/mcp"), enabled: true), TestContext.Current.CancellationToken);
        Assert.Equal("error", Assert.Single(registry.Snapshots).Status);
        Assert.Empty(registry.Tools);
    }

    [Fact]
    public void HeadersCannotOverrideSessionOrInjectLines()
    {
        Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", new Uri("http://127.0.0.1/mcp"), headers:
            new Dictionary<string, string> { ["Mcp-Session-Id"] = "spoofed" }));
        Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", new Uri("http://example.test/mcp"), headers:
            new Dictionary<string, string> { ["X-Example"] = "ok\r\nX-Injected: yes" }));
    }

    [Theory]
    [InlineData(McpTransport.StreamableHttp)]
    [InlineData(McpTransport.ServerSentEvents)]
    public void BothHttpTransportsAcceptCustomHeadersOnNonLoopbackHosts(McpTransport transport)
    {
        var config = new McpServerConfiguration("s", "name", new Uri("http://example.test/mcp"), transport,
            headers: new Dictionary<string, string> { ["Authorization"] = "Bearer synthetic", ["X-Team"] = "demo" });
        Assert.Equal("demo", config.WithEnabled(true).Headers["x-team"]);
        Assert.True(config.RequiresHeaders);
    }

    [Fact]
    public async Task NonLoopbackHttpSendsConfiguredHeadersToTheSelectedEndpoint()
    {
        int seen = 0;
        var handler = new RpcHandler(root =>
        {
            var method = root.GetProperty("method").GetString();
            if (method == "notifications/initialized") return null;
            object result = method == "initialize" ? new { protocolVersion = "2025-11-25" } : new { tools = Array.Empty<object>() };
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = root.GetProperty("id").GetInt64(), result });
        }, request =>
        {
            Assert.Equal("http://example.test/mcp", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer synthetic", request.Headers.Authorization!.ToString());
            Assert.Equal("demo", Assert.Single(request.Headers.GetValues("X-Team")));
            seen++;
        });
        using var http = new HttpClient(handler);
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(new("s", "Synthetic", new Uri("http://example.test/mcp"), enabled: true,
            headers: new Dictionary<string, string> { ["Authorization"] = "Bearer synthetic", ["X-Team"] = "demo" }),
            TestContext.Current.CancellationToken);
        Assert.Equal(3, seen);
    }

    private sealed class RpcHandler(Func<JsonElement, string?> respond, Action<HttpRequestMessage>? inspect = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            inspect?.Invoke(request);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = respond(document.RootElement);
            return new(body is null ? System.Net.HttpStatusCode.Accepted : System.Net.HttpStatusCode.OK)
                { Content = new StringContent(body ?? "", System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
