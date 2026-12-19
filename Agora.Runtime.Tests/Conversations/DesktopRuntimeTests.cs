using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopRuntimeTests
{
    [Fact]
    public void DefaultRootIsLocalApplicationDataAndSettingsPreserveUnknownValues()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgoraDesktop"),
            DesktopDataPaths.ForCurrentUser().Root);
        Assert.Throws<ArgumentException>(() => new DesktopDataPaths("relative"));
        var paths = Paths();
        var settings = new DesktopSettingsStore(paths);
        Assert.False(Directory.Exists(paths.Root));
        settings.Update(root => root["future"] = new System.Text.Json.Nodes.JsonObject { ["value"] = 3 });
        settings.Update(root => root["model"] = "synthetic");
        Assert.Equal(3, settings.Read().Element.GetProperty("future").GetProperty("value").GetInt32());
        File.WriteAllText(paths.Settings, "{\"version\":99,\"retained\":true}");
        var before = File.ReadAllBytes(paths.Settings);
        Assert.Throws<InvalidDataException>(() => settings.Update(root => root["model"] = "wrong"));
        Assert.Equal(before, File.ReadAllBytes(paths.Settings));
    }

    [Fact]
    public async Task DurableCatalogAndRealConversationReopenWithoutStartingNetwork()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var paths = Paths();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            Assert.Empty(runtime.Store.ReadConversations());
            var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.Store.Changed += id => changed.TrySetResult(id);
            runtime.Store.Changed += _ => throw new InvalidOperationException("observer fault must not undo commit");
            var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"),
                token: TestContext.Current.CancellationToken);
            var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(result.Persisted);
            Assert.Null(result.Error);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("c", await changed.Task.WaitAsync(TestContext.Current.CancellationToken));
            Assert.Equal("question", Assert.Single(runtime.Store.ReadConversations()).Title);
        }
        await using var reopened = new DesktopRuntime(paths, http);
        var graph = await reopened.OpenAsync("c", TestContext.Current.CancellationToken);
        var selected = DesktopRuntime.SelectedMessages(graph!);
        Assert.Equal(2, selected.Count);
        Assert.Equal("answer", selected[1].Payload.Element.GetProperty("text").GetString());
        Assert.Equal(1, server.RequestCount);
        using var response = await http.GetAsync(server.Endpoint, TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task ExplicitOpenRecoversOrphanWithoutResumingItOrOtherConversation()
    {
        var paths = Paths();
        Directory.CreateDirectory(paths.Root);
        using (var store = SqliteStorageCheckpointTests.Create(paths.Database)) { }
        await using var runtime = new DesktopRuntime(paths);
        var graph = await runtime.OpenAsync("c", TestContext.Current.CancellationToken);
        Assert.Equal(RunEndReason.ProcessRecovered, Assert.Single(graph!.Runs).EndReason);
        Assert.IsType<RunState.Idle>(await runtime.Host.OpenConversation("c").ReadStateAsync());
        Assert.Equal(StoredMessageStatus.Stopped, graph.Messages.Single(m => m.Role == StoredMessageRole.Model).Status);
    }

    [Fact]
    public async Task ColdStartSettlesOrphanedRunsBeforeAnythingOpensTheConversation()
    {
        var paths = Paths();
        Directory.CreateDirectory(paths.Root);
        using (var store = SqliteStorageCheckpointTests.Create(paths.Database))
        {
            Assert.Equal("c", Assert.Single(store.ReadGeneratingConversations()));
        }
        await using var runtime = new DesktopRuntime(paths);
        Assert.Empty(runtime.ReadGeneratingConversations());
        Assert.Empty(runtime.Store.ReadGeneratingConversations());
        var run = Assert.Single(runtime.Store.ReadSnapshot("c")!.Runs);
        Assert.False(run.IsLive);
        Assert.Equal(RunEndReason.ProcessRecovered, run.EndReason);
        Assert.Equal(StoredMessageStatus.Stopped,
            runtime.Store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model).Status);
        var graph = await runtime.OpenAsync("c", TestContext.Current.CancellationToken);
        Assert.IsType<RunState.Idle>(await runtime.Host.OpenConversation("c").ReadStateAsync());
        Assert.Equal(RunEndReason.ProcessRecovered, Assert.Single(graph!.Runs).EndReason);
    }

    internal static DesktopDataPaths Paths() => new(Path.Combine(TestStorage.Root,
        "desktop-" + Guid.NewGuid().ToString("N")));
}
