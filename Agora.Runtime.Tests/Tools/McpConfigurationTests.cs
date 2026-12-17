using System.Net;
using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpConfigurationTests
{
    [Fact]
    public async Task ExactRefreshCoalescesAndDisableCancelsOldBuild()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref requests); started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(); }
            return new(HttpStatusCode.OK);
        }));
        await using var registry = new McpRegistry(http);
        var enabled = new McpServerConfiguration("s", "Synthetic", new Uri("http://127.0.0.1/mcp"), enabled: true);
        var first = registry.ConfigureAsync(enabled, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = registry.ConfigureAsync(enabled, TestContext.Current.CancellationToken);
        Assert.Equal(1, requests);
        await registry.ConfigureAsync(new("s", "Synthetic", enabled.Endpoint), TestContext.Current.CancellationToken);
        await Task.WhenAll(first, second).WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal("disabled", Assert.Single(registry.Snapshots).Status);
        Assert.Empty(registry.Tools);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task SavedServersPreserveUnknownSettingsButNeverPersistSessionHeadersOrReconnectWithoutThem()
    {
        var paths = DesktopRuntimeTests.Paths();
        int calls = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }));
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            runtime.Settings.Update(root => root["unknown"] = true);
            await runtime.SaveMcpAsync(new("s", "Synthetic", new Uri("http://127.0.0.1/mcp"), enabled: true,
                headers: new Dictionary<string, string> { ["Authorization"] = "synthetic-session-secret" }), TestContext.Current.CancellationToken);
            Assert.Equal(4, calls); // Initial request plus three transient retries.
            Assert.DoesNotContain("synthetic-session-secret", File.ReadAllText(paths.Settings));
            Assert.DoesNotContain("Authorization", File.ReadAllText(paths.Settings));
            Assert.True(runtime.Settings.Read().Element.GetProperty("unknown").GetBoolean());
        }
        await using var reopened = new DesktopRuntime(paths, http);
        var saved = Assert.Single(reopened.McpConfigurations);
        Assert.True(saved.Enabled); Assert.True(saved.RequiresHeaders); Assert.Empty(saved.Headers);
        await reopened.RefreshMcpAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, calls);
        await reopened.RemoveMcpAsync(saved.Id, TestContext.Current.CancellationToken);
        Assert.Empty(reopened.McpConfigurations);
        Assert.True(reopened.Settings.Read().Element.GetProperty("unknown").GetBoolean());
    }

    [Fact]
    public async Task MasterSwitchDisconnectsWithoutLosingServerSelectionOrConnectingOnSaveWhileOff()
    {
        int calls = 0;
        var paths = DesktopRuntimeTests.Paths();
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = doc.RootElement;
            if (!body.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result = body.GetProperty("method").GetString() == "initialize" ? new { protocolVersion = "2025-11-25" }
                : new { tools = new[] { new { name = "fixture" } } };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.GetInt64(), result })) };
        }));
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            Assert.False(runtime.McpToolsEnabled);
            await runtime.SetMcpToolsEnabledAsync(false);
            await runtime.SaveMcpAsync(new("server", "Test", new Uri("http://127.0.0.1/mcp"), enabled: true), TestContext.Current.CancellationToken);
            await runtime.RefreshMcpAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, calls);
            await runtime.SetMcpToolsEnabledAsync(true);
            Assert.Single(runtime.Mcp.Tools);
            await runtime.SetMcpToolsEnabledAsync(false);
            Assert.Empty(runtime.Mcp.Tools);
            Assert.True(Assert.Single(runtime.McpConfigurations).Enabled);
        }
        int previous = calls;
        await using var next = new DesktopRuntime(paths, http);
        Assert.False(next.McpToolsEnabled);
        await next.RefreshMcpAsync(TestContext.Current.CancellationToken);
        Assert.Equal(previous, calls);
        await next.SetMcpToolsEnabledAsync(true);
        Assert.Single(next.Mcp.Tools);
    }

    [Fact]
    public async Task DisabledRemoteToolIsNeverPublished()
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result = root.GetProperty("method").GetString() == "initialize" ? new { protocolVersion = "2025-11-25" } :
                new { tools = new[] { new { name = "denied" }, new { name = "allowed" } } };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.GetInt64(), result })) };
        }));
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(new("s", "Synthetic", new Uri("http://127.0.0.1/mcp"), enabled: true, disabledTools: ["denied"]), TestContext.Current.CancellationToken);
        Assert.Equal(McpRegistry.PublicName("s", "allowed"), Assert.Single(registry.Tools).Name);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
