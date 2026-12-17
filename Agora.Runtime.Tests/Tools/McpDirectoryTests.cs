using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpDirectoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly OpenAiChatConfiguration Config = new(new Uri("https://example.invalid/v1/chat/completions"), "model");
    private static Task<AgentToolResult> Call(AgentToolRegistry tools, string name, object args) =>
        tools.ExecuteAsync(new ProviderToolCall("call", "call", name, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);

    [Fact]
    public async Task DirectoryIsStableAndListsOnlyEnabledToolsWithoutConnecting()
    {
        var handler = new Rpc();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        AgentToolRegistry Tools() => runtime.BuildTools("chat", Config, false);
        Assert.DoesNotContain(Tools().Entries, e => e.Name.StartsWith("mcp_"));
        await runtime.SetMcpToolsEnabledAsync(true);
        Assert.Equal(new[] { "mcp_list_servers", "mcp_search_tools", "mcp_call_tool" },
            Tools().Entries.Where(e => e.Name.StartsWith("mcp_")).Select(e => e.Name));
        await runtime.SaveMcpAsync(new("zzz", "Server Z", new Uri("https://secret.invalid"), enabled: true,
            headers: new Dictionary<string, string> { ["Authorization"] = "synthetic-secret" }), Token);
        await runtime.SaveMcpAsync(new("abc", "Server A", new Uri("https://secret.invalid"), enabled: true, disabledTools: ["echo"]), Token);
        var registry = Tools();
        var prefix = registry.Definitions().ToJsonString();
        Assert.Contains("Server Z", prefix);
        Assert.DoesNotContain("internal description", prefix);
        Assert.DoesNotContain("synthetic-secret", prefix);
        Assert.DoesNotContain("secret.invalid", prefix);
        int count = handler.Count;
        var listing = await Call(registry, "mcp_list_servers", new { limit = 1 });
        using var list = JsonDocument.Parse(listing.Content);
        var first = Assert.Single(list.RootElement.GetProperty("servers").EnumerateArray());
        Assert.Equal("abc", first.GetProperty("server_id").GetString());
        Assert.Equal(0, first.GetProperty("available_tool_count").GetInt32());
        Assert.Equal(1, list.RootElement.GetProperty("next_offset").GetInt32());
        Assert.DoesNotContain("secret.invalid", listing.Content);
        Assert.Contains("invalid_server", (await Call(registry, "mcp_search_tools", new { query = "", server_id = "none" })).Content);
        Assert.Contains("\"total\":0", (await Call(registry, "mcp_search_tools", new { query = "", server_id = "abc" })).Content);
        var search = await Call(registry, "mcp_search_tools", new { query = "internal exact_nested_property" });
        using var page = JsonDocument.Parse(search.Content);
        var descriptor = Assert.Single(page.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("echo", descriptor.GetProperty("name").GetString());
        Assert.Contains("exact_nested_property", descriptor.GetProperty("input_schema").GetRawText());
        Assert.Equal(count, handler.Count);
        var id = descriptor.GetProperty("tool_id").GetString()!;
        Assert.True((await Call(registry, id, new { })).IsError);
        Assert.True((await Call(registry, "mcp_call_tool", new { tool_id = id, arguments = "{}" })).IsError);
        Assert.True((await Call(registry, "mcp_call_tool", new { tool_id = id, arguments = new { }, server_id = "zzz" })).IsError);
        Assert.Equal(count, handler.Count);
        var result = await Call(registry, "mcp_call_tool", new { tool_id = id, arguments = new { nested = new { value = 1 } } });
        Assert.False(result.IsError, result.Content);
        Assert.Contains("structuredContent", result.Content);
        Assert.Equal("Server Z", result.ToolTarget);
        Assert.Equal("echo", result.ToolDisplayName);
        Assert.DoesNotContain("iVBOR", result.Content);
        Assert.Single(result.Images!);
        Assert.Equal(count + 1, handler.Count);
        Assert.Equal(prefix, Tools().Definitions().ToJsonString());
        await runtime.RemoveMcpAsync("zzz", Token);
        Assert.True((await Call(registry, "mcp_call_tool", new { tool_id = id, arguments = new { } })).IsError);
        await runtime.SetMcpToolsEnabledAsync(false);
        Assert.True((await Call(registry, "mcp_list_servers", new { })).IsError);
    }

    [Fact]
    public async Task ReopenDefersReconnectionUntilAuthorizedSearchAndRechecksChatPermissions()
    {
        var paths = DesktopRuntimeTests.Paths();
        var handler = new Rpc();
        using var http = new HttpClient(handler);
        await using (var runtime = new DesktopRuntime(paths, http))
            await runtime.SaveMcpAsync(new("saved", "Server", new Uri("https://example.invalid"), enabled: true), Token);
        int prior = handler.Count;
        await using var current = new DesktopRuntime(paths, http);
        var directory = current.BuildTools("chat", Config, false);
        var listing = await Call(directory, "mcp_list_servers", new { });
        Assert.Contains("idle", listing.Content);
        Assert.True((await Call(directory, "mcp_search_tools", new { query = "", server_id = "other" })).IsError);
        Assert.Equal(prior, handler.Count);
        var search = await Call(directory, "mcp_search_tools", new { query = "echo" });
        Assert.False(search.IsError, search.Content);
        Assert.Contains("exact_nested_property", search.Content);
        Assert.Equal(prior + 3, handler.Count);
        await current.SetChatToolGroupAsync("chat", "mcp", false);
        Assert.True((await Call(directory, "mcp_list_servers", new { })).IsError);
    }

    [Fact]
    public void StreamingMetadataOnlyUsesCompleteRootIdsWithinBoundedPrefix()
    {
        Assert.Equal("found", DesktopRuntime.StreamingMcpId("{\"tool_id\":\"found\",\"arguments\":{\"nested\":"));
        Assert.Equal("found", DesktopRuntime.StreamingMcpId("{\"arguments\":{\"tool_id\":\"wrong\"},\"tool_id\":\"found\"}"));
        Assert.Null(DesktopRuntime.StreamingMcpId("{\"arguments\":{\"tool_id\":\"wrong\"}"));
        Assert.Null(DesktopRuntime.StreamingMcpId("{\"tool_id\":\"partial"));
        Assert.Null(DesktopRuntime.StreamingMcpId("{\"tool_id\":\"first\",\"tool_id\":\"second\"}"));
        Assert.Null(DesktopRuntime.StreamingMcpId("{\"arguments\":{\"description\":\"" + new string('x', 5000) + "\"},\"tool_id\":\"late\"}"));
    }

    [Fact]
    public async Task OversizedSchemasYieldOneValidSkippableItem()
    {
        using var http = new HttpClient(new Rpc(new string('"', 110_000)));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        await runtime.SaveMcpAsync(new("one", "Server", new Uri("https://example.invalid"), enabled: true), Token);
        var result = await Call(runtime.BuildTools("chat", Config, false), "mcp_search_tools", new { query = "" });
        using var page = JsonDocument.Parse(result.Content);
        var item = Assert.Single(page.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("schema_too_large", item.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, page.RootElement.GetProperty("next_offset").ValueKind);
    }

    private sealed class Rpc(string description = "internal description") : HttpMessageHandler
    {
        internal int Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString();
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            object result = method switch
            {
                "initialize" => new { protocolVersion = "2025-11-25" },
                "tools/list" => new { tools = new[] { new { name = "echo", description,
                    inputSchema = new { type = "object", properties = new { nested = new { type = "object",
                        properties = new { exact_nested_property = new { type = "number" } } } } } } } },
                "tools/call" => new { structuredContent = new { id = 42 }, content = new[] {
                    new { type = "image", mimeType = "image/png", data = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIW2P4//8/AwAI/AL+KDv+5AAAAABJRU5ErkJggg==" } } },
                _ => throw new InvalidOperationException(method)
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(
                new { jsonrpc = "2.0", id = root.GetProperty("id").GetInt64(), result }), Encoding.UTF8, "application/json") };
        }
    }
}
