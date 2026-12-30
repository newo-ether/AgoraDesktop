using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class RuntimeOwnershipTests
{
    [Fact]
    public async Task ReplacedThenRestoredCredentialStillRetiresOutstandingModelList()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new PauseTransport("/models", new Models());
        using var http = new HttpClient(request);
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        var gate = new object();
        var keys = new ProviderKeyStore(new MemoryProviderKeyVault(), gate);
        var state = new ProviderPublication(gate, keys, new DesktopSettingsStore(paths), () => false);
        var connections = new ProviderConnections(state);
        var catalog = new ModelCatalogOperations(state, connections, http);
        connections.SaveProvider(new("Sample", ProviderProtocol.OpenAiChat, "https://example.invalid", false, []));
        connections.SetProviderKey("Sample", "first");
        var late = catalog.Sync.SyncProviderModelsAsync("Sample", deadline.Token);
        try
        {
            await request.Arrived.Task.WaitAsync(deadline.Token);
            connections.SetProviderKey("Sample", "replacement");
            connections.SetProviderKey("Sample", "first");
            catalog.Sync.SetFetchedModels("Sample", ["current"]);
        }
        finally { request.Resume.TrySetResult(); }
        var result = await late.WaitAsync(deadline.Token);
        Assert.Null(result.Models);
        Assert.Equal("Provider changed during sync. Please sync again.", result.Error);
        Assert.Equal("current", Assert.Single(catalog.Sync.ReadFetchedModels()["Sample"]));
        Assert.Equal("first", state.GetProviderKey("Sample"));
        await keys.CloseAsync();
    }

    [Fact]
    public async Task StopDrainsExactlyOneRemoteCancellationAfterForegroundPollExpired()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var fixture = new ConchFixture { State = "running" };
        using var request = new PauseTransport("/jobs/stop", fixture);
        using var http = new HttpClient(request);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(root => { root["shellEnabled"] = true; root["shellConfirmEnabled"] = false; });
        runtime.SaveConch(new("s", "Synthetic", new Uri("http://127.0.0.1:1/"), true), ConchFixture.Credential);
        var config = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/"), "model");
        var tools = runtime.BuildTools("c", config, false);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = runtime.Host.OpenConversation("c");
        var input = new DirectSendRequest("c", new JsonObjectPayload("""{"text":"remote"}"""), "model",
            newConversation: new StoredConversation("c", "Synthetic", null, 1, 1), conversationModelId: "model");
        var run = await chat.SendAsync(input, async context =>
        {
            var call = new ProviderToolCall("call", "call", "shell_exec",
                """{"server":"Synthetic","command":"fixture","workdir":"remote","timeout_ms":1}""",
                JsonSerializer.SerializeToElement(new { }));
            var result = await tools.ExecuteAsync(call, context.CancellationToken);
            Assert.Contains("synthetic-job", result.Content);
            expired.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
            throw new InvalidOperationException();
        }, deadline.Token);
        await expired.Task.WaitAsync(deadline.Token);
        var stop = chat.StopAsync(deadline.Token);
        try
        {
            await request.Arrived.Task.WaitAsync(deadline.Token);
            Assert.False(stop.IsCompleted);
        }
        finally { request.Resume.TrySetResult(); }
        await stop.WaitAsync(deadline.Token);
        Assert.True((await run!.Completion.WaitAsync(deadline.Token)).Persisted);
        Assert.Equal("stopped", fixture.State);
        Assert.Single(fixture.Paths, path => path == "/jobs/stop");
    }

    [Fact]
    public async Task CancelledRemoteDraftRetiresOnlyItsOwnOverrides()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using var store = new SqliteConversationStore(paths.Database);
        await using var host = new RuntimeHost(store);
        var settings = new DesktopSettingsStore(paths);
        static bool Fallback(string key, bool fallback) => fallback;
        var controls = new ChatControls(store, host, new(settings, Fallback), new(settings), Fallback);
        var patch = new JsonObject { ["codeExecutionEnabled"] = true };
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            controls.WithDraftAsync<bool>("draft", patch, "temporary", async () =>
            {
                Assert.True(controls.ChatSwitch("draft", "codeExecutionEnabled"));
                Assert.Equal("temporary", controls.ReadConversationSystemPromptId("draft"));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    controls.WithDraftAsync("draft", patch, "conflict", () => Task.FromResult(false)));
                await controls.SetChatSwitchAsync("draft", "codeExecutionEnabled", false);
                await controls.SetChatSwitchAsync("draft", "googleSearchEnabled", true);
                throw new OperationCanceledException(token);
            }));
        Assert.False(controls.ChatSwitch("draft", "codeExecutionEnabled"));
        Assert.True(controls.ChatSwitch("draft", "googleSearchEnabled"));
        Assert.Null(controls.ReadConversationSystemPromptId("draft"));
        Assert.Null(store.ReadChatHeader("draft"));
    }

    private sealed class PauseTransport(string path, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == path)
            {
                Arrived.TrySetResult();
                await Resume.Task.WaitAsync(token);
            }
            return await base.SendAsync(request, token);
        }
    }

    private sealed class Models : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"late"}]}""")
            });
    }
}
