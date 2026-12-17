using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpStdioTests
{
    private static CancellationTokenSource Deadline()
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(25));
        return cancellation;
    }

    [Fact]
    public async Task ActualProcessInitializesPingsCallsAndDisposesWithoutHttpOrInheritedSecrets()
    {
        using var deadline = Deadline();
        using var fixture = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        string? previous = Environment.GetEnvironmentVariable("AGORA_TEST_UNRELATED_SECRET");
        Environment.SetEnvironmentVariable("AGORA_TEST_UNRELATED_SECRET", "must-not-reach-tool-process");
        int pid;
        try
        {
            await using (var client = new McpClient(http, fixture.Configuration(marker: "quote\" spaces \\ and \u4e2d\u6587")))
            {
                Assert.Equal("echo", Assert.Single(await client.ListToolsAsync(deadline.Token)).Name);
                pid = await fixture.PidAsync(deadline.Token);
                using var args = JsonDocument.Parse("{\"value\":\"line\\nquoted\\\"\"}");
                var result = await client.CallAsync("echo", args.RootElement, deadline.Token);
                Assert.False(result.IsError);
                using var response = JsonDocument.Parse(result.Content);
                using var text = JsonDocument.Parse(response.RootElement.GetProperty("content")[0].GetProperty("text").GetString()!);
                Assert.Equal("line\nquoted\"", text.RootElement.GetProperty("value").GetString());
                Assert.Equal("quote\" spaces \\ and \u4e2d\u6587", text.RootElement.GetProperty("marker").GetString());
                Assert.Equal(fixture.DirectoryPath, text.RootElement.GetProperty("cwd").GetString(), ignoreCase: true);
                Assert.Equal(JsonValueKind.Null, text.RootElement.GetProperty("parent").ValueKind);
                Assert.True(StdioMcpFixture.Running(pid));
            }
            Assert.False(StdioMcpFixture.Running(pid));
        }
        finally { Environment.SetEnvironmentVariable("AGORA_TEST_UNRELATED_SECRET", previous); }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("eof")]
    [InlineData("partial")]
    [InlineData("oversize")]
    public async Task BrokenSessionNeverPublishesToolsAndClosesOwnedProcess(string scenario)
    {
        using var deadline = Deadline();
        using var fixture = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(fixture.Configuration(scenario), deadline.Token);
        Assert.Equal("error", Assert.Single(registry.Snapshots).Status);
        Assert.Empty(registry.Tools);
        Assert.False(StdioMcpFixture.Running(await fixture.PidAsync(deadline.Token)));
    }

    [Fact]
    public async Task CancellationClosesBlockedProcessAndNextExplicitOperationStartsNewSession()
    {
        using var deadline = Deadline();
        using var fixture = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        await using var client = new McpClient(http, fixture.Configuration("block"));
        await client.ListToolsAsync(deadline.Token);
        int first = await fixture.PidAsync(deadline.Token);
        using var args = JsonDocument.Parse("{}");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var call = client.CallAsync("echo", args.RootElement, cancel.Token);
        await fixture.WaitForCallAsync(deadline.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.False(StdioMcpFixture.Running(first));
        await client.ListToolsAsync(deadline.Token);
        int second = await fixture.PidAsync(deadline.Token);
        Assert.NotEqual(first, second);
        await client.DisposeAsync();
        Assert.False(StdioMcpFixture.Running(second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableAndExitCancelActiveCallsAndInvalidatePublishedTools(bool exit)
    {
        using var deadline = Deadline();
        using var fixture = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        await using var registry = new McpRegistry(http);
        var config = fixture.Configuration("block");
        await registry.ConfigureAsync(config, deadline.Token);
        int pid = await fixture.PidAsync(deadline.Token);
        var tool = Assert.Single(registry.Tools);
        using var args = JsonDocument.Parse("{}");
        var call = tool.ExecuteAsync(args.RootElement, deadline.Token);
        await fixture.WaitForCallAsync(deadline.Token);
        if (exit) await registry.DisposeAsync();
        else await registry.ConfigureAsync(config.WithEnabled(false), deadline.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.False(StdioMcpFixture.Running(pid));
        Assert.Empty(registry.Tools);
        Assert.True((await tool.ExecuteAsync(args.RootElement, deadline.Token)).IsError);
    }

    [Fact]
    public async Task ReplacingServerClosesOldProcessAndKeepsNewIdentity()
    {
        using var deadline = Deadline();
        using var first = new StdioMcpFixture();
        using var second = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        await using var registry = new McpRegistry(http);
        await registry.ConfigureAsync(first.Configuration(), deadline.Token);
        int pid = await first.PidAsync(deadline.Token);
        var stale = Assert.Single(registry.Tools);
        await registry.ConfigureAsync(second.Configuration(marker: "replacement"), deadline.Token);
        Assert.False(StdioMcpFixture.Running(pid));
        Assert.True(StdioMcpFixture.Running(await second.PidAsync(deadline.Token)));
        using var args = JsonDocument.Parse("{}");
        Assert.True((await stale.ExecuteAsync(args.RootElement, deadline.Token)).IsError);
        Assert.Contains("replacement", (await Assert.Single(registry.Tools).ExecuteAsync(args.RootElement, deadline.Token)).Content);
    }

    [Fact]
    public async Task SavedEnvironmentNeverPersistsAndReopenRequiresExplicitSessionValues()
    {
        using var deadline = Deadline();
        using var fixture = new StdioMcpFixture();
        using var http = new HttpClient(new NoNetwork());
        var paths = DesktopRuntimeTests.Paths();
        int pid;
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            await runtime.SaveMcpAsync(fixture.Configuration(), deadline.Token);
            Assert.Equal("connected", Assert.Single(runtime.Mcp.Snapshots).Status);
            pid = await fixture.PidAsync(deadline.Token);
            string settings = await File.ReadAllTextAsync(paths.Settings, deadline.Token);
            Assert.DoesNotContain("synthetic-session-secret", settings);
            Assert.DoesNotContain("AGORA_TEST_MARKER", settings);
        }
        Assert.False(StdioMcpFixture.Running(pid));
        await using var reopened = new DesktopRuntime(paths, http);
        var saved = Assert.Single(reopened.McpConfigurations);
        Assert.Equal(McpTransport.Stdio, saved.Transport);
        Assert.Null(saved.Endpoint);
        Assert.Equal(fixture.Configuration().Command, saved.Command);
        Assert.Equal(fixture.Configuration().Arguments, saved.Arguments);
        Assert.True(saved.Enabled); Assert.True(saved.RequiresEnvironment); Assert.Empty(saved.Environment);
        await reopened.RefreshMcpAsync(deadline.Token);
        Assert.Empty(reopened.Mcp.Tools);
        Assert.False(StdioMcpFixture.Running(pid));
        await Assert.ThrowsAsync<ArgumentException>(() => reopened.SaveMcpAsync(saved, deadline.Token));
        await reopened.RemoveMcpAsync(saved.Id, deadline.Token);
        Assert.Empty(reopened.McpConfigurations);
    }

    [Fact]
    public void StdioRejectsShellFilePathsAndMixedTransportFields()
    {
        using var fixture = new StdioMcpFixture();
        var valid = fixture.Configuration();
        foreach (string path in new[] { "relative.exe", @"C:\synthetic\tool.cmd", @"C:\synthetic\tool.BAT", @"C:\synthetic\tool.ps1" })
            Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", null, McpTransport.Stdio, command: path));
        Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", new Uri("http://localhost/mcp"), McpTransport.Stdio, command: valid.Command));
        Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", null, McpTransport.Stdio, command: valid.Command,
            headers: new Dictionary<string, string> { ["Authorization"] = "synthetic" }));
        Assert.Throws<ArgumentException>(() => new McpServerConfiguration("s", "name", null, McpTransport.Stdio, command: valid.Command,
            environment: new Dictionary<string, string> { ["bad=name"] = "synthetic" }));
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Stdio must not send an HTTP request.");
    }
}
