using System.Net;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class McpServerCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static McpServerConfiguration Example(string id = "server", string value = "synthetic") =>
        new(id, "Fixture", new Uri("https://example.invalid/mcp"), headers: new Dictionary<string, string>
        {
            ["X-Fixture"] = value
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleEntryCannotEditToggleReconnectOrRemoveAReusedId(bool remove)
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var catalog = runtime.McpServers;
        await runtime.SetMcpToolsEnabledAsync(true);
        var first = Example();
        await runtime.SaveMcpAsync(first, Ct);
        var stale = Assert.Single(catalog.Read());
        var edit = catalog.BeginEdit(stale);
        if (remove) await runtime.RemoveMcpAsync(first.Id, Ct);
        var replacement = remove ? first : Example(value: "replacement");
        await runtime.SaveMcpAsync(replacement, Ct);
        var before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => catalog.BeginEdit(stale));
        Assert.Throws<InvalidOperationException>(() => catalog.SetEnabled(stale, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SaveAsync(stale, edit.WithEnabled(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RefreshAsync(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SaveAsync(null, first));
        Assert.False(await catalog.PrepareDeletion(stale).TryCommitAsync());
        Assert.Equal(0, handler.Count);
        Assert.Same(replacement, catalog.BeginEdit(Assert.Single(catalog.Read())));
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.DoesNotContain("synthetic", before);
        Assert.DoesNotContain("replacement", before);
        var change = catalog.SetEnabled(catalog.Read().Single(), true);
        await change.Completion;
        Assert.Equal(1, handler.Count);
        Assert.True(change.Entry.Enabled);
        Assert.Same(change.Entry, Assert.Single(catalog.Read()));
    }

    [Fact]
    public async Task OnlyTheAffectedRowIsPatchedAndACompetingWriteAbortsBothPublicationAndFetch()
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var catalog = runtime.McpServers;
        await runtime.SetMcpToolsEnabledAsync(true);
        await runtime.SaveMcpAsync(Example(), Ct);
        var entry = Assert.Single(catalog.Read());
        await runtime.SaveMcpAsync(Example("unrelated"), Ct);
        runtime.Settings.Update(root =>
        {
            root["mcpServers"]![0]!["future"] = new JsonObject { ["value"] = 19 };
            root["mcpServers"]![1]!["name"] = "External";
        });
        await catalog.SaveAsync(entry, Example(value: "new"));
        var next = runtime.Settings.Read().Element.GetProperty("mcpServers");
        Assert.Equal(19, next[0].GetProperty("future").GetProperty("value").GetInt32());
        Assert.Equal("External", next[1].GetProperty("name").GetString());
        entry = catalog.Read().Single(item => item.Id == "server");
        runtime.Settings.Update(root => root["mcpServers"]![0]!["endpoint"] = "https://changed.invalid/mcp");
        var before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => catalog.BeginEdit(entry));
        Assert.Throws<InvalidOperationException>(() => catalog.SetEnabled(entry, true));
        Assert.False(await catalog.PrepareDeletion(entry).TryCommitAsync());
        Assert.Equal(0, handler.Count);
        Assert.Equal(before, runtime.Settings.Read().Json);
    }

    [Fact]
    public async Task RegistryObserversCanEditTheCatalogDuringBulkRefreshWithoutInvalidatingTheBatch()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await runtime.SaveMcpAsync(Example(), Ct);
        await runtime.SaveMcpAsync(Example("second"), Ct);
        var thread = Environment.CurrentManagedThreadId;
        bool reentered = false;
        Task? nested = null;
        void Changed()
        {
            if (Environment.CurrentManagedThreadId != thread || reentered) return;
            reentered = true;
            nested = runtime.SaveMcpAsync(Example("third"), Ct);
        }
        runtime.Mcp.Changed += Changed;
        Task batch;
        try { batch = runtime.RefreshMcpAsync(Ct); }
        finally { runtime.Mcp.Changed -= Changed; }
        Assert.NotNull(nested);
        await Task.WhenAll(batch, nested);
        Assert.Equal(3, runtime.McpConfigurations.Count);
        Assert.Equal(3, runtime.Mcp.Snapshots.Count);
    }

    [Fact]
    public async Task StaleMasterClickAndEditorCannotReenableAfterRevocation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await runtime.SetMcpToolsEnabledAsync(true);
        await runtime.SaveMcpAsync(Example(), Ct);
        var row = Assert.Single(runtime.McpServers.Read());
        await runtime.SetMcpToolsEnabledAsync(false);
        var before = runtime.Settings.Read().Json;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.McpServers.ChangeEnabledAsync(true));
        Assert.Throws<InvalidOperationException>(() => runtime.McpServers.SetEnabled(row, true));
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.False(runtime.McpToolsEnabled);
    }

    [Fact]
    public async Task CanceledWaiterLeavesDiscoveryOwnedByRegistryUntilBothExitCallsDrainIt()
    {
        using var handler = new Recorder(hold: true);
        using var http = new HttpClient(handler);
        var registry = new McpRegistry(http);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var refresh = registry.ConfigureAsync(Example().WithEnabled(true), caller.Token);
        try
        {
            await handler.Started.Task.WaitAsync(Ct);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
            Assert.False(handler.Cancelled.Task.IsCompleted);
            var first = registry.DisposeAsync().AsTask();
            var second = registry.DisposeAsync().AsTask();
            await handler.Cancelled.Task.WaitAsync(Ct);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            handler.Release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(Ct);
            Assert.Empty(registry.Tools);
        }
        finally
        {
            handler.Release.TrySetResult();
            await registry.DisposeAsync();
        }
    }

    private sealed class Recorder(bool hold = false) : HttpMessageHandler
    {
        public int Count;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            using var registration = token.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            if (hold) await Release.Task;
            token.ThrowIfCancellationRequested();
            return new(HttpStatusCode.BadRequest);
        }
    }
}
