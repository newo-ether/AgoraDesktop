using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebChatParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ModelPickerRespectsOrderVisibilityAliasAndAmbiguousLegacyIds()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://relay.example", false, ["a", "z"]));
        runtime.SetProviderModels("Ollama", ["a"]);
        runtime.SaveProvider(runtime.GetProvider("Ollama")! with { BaseUrl = "http://127.0.0.1:1" });
        runtime.SetModelAlias(new("Relay", "a"), "Fast");
        runtime.SetEnabledModels([new("Relay", "z"), new("Relay", "a"), new("Ollama", "a"), new("OpenAI", "orphan")]);
        var state = runtime.ReadChatModels("Relay:a");
        Assert.Equal(["A", "Fast (Relay)", "Z (Relay)"], state.Choices.Select(c => c.Label));
        Assert.Equal("Relay:a", state.Configuration?.Model);
        Assert.Equal("a", state.Configuration?.ApiModel);
        Assert.Null(runtime.ReadChatModels("a").Configuration);
        Assert.Equal("Relay:z", runtime.ReadChatModels("z").Configuration?.Model);
        Assert.Null(runtime.ActiveConfiguration);
    }

    [Fact]
    public async Task ModelUpdatesAreFieldSpecificAndChatControlsSurviveFirstSendAndReopen()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a", "b"]));
            runtime.SetEnabledModels([new("Relay","a"), new("Relay","b")]);
            runtime.SelectProviderModel(new("Relay","a"));
            await runtime.SetChatToolGroupAsync("c", "memory", false);
            await runtime.SetChatSwitchAsync("c", "thinkingEnabled", false);
            await runtime.SetGenerationParametersAsync("c", new(8192), Token);
            var config = runtime.ReadChatModels(null).Configuration!;
            var run = await runtime.SendAsync("c", "question", config, token: Token);
            await run!.Completion.WaitAsync(Token);
            var request = await server.NextRequestAsync(Token);
            Assert.DoesNotContain("memory_create", request.Body);
            Assert.Equal("a", JsonDocument.Parse(request.Body).RootElement.GetProperty("model").GetString());
            var old = runtime.Store.ReadSnapshot("c")!.Conversation;
            runtime.Store.RenameConversation(old, "Renamed", old.DataChangedAt + 1);
            await runtime.SelectConversationModelAsync(old, new("Relay","b"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SelectConversationModelAsync(old, new("Relay","a")));
            Assert.Equal("a", runtime.ActiveConfiguration?.Model);
            Assert.True(runtime.ReadChatThinking("elsewhere").Enabled);
        }
        await using var reopened = new DesktopRuntime(paths);
        var current = reopened.Store.ReadSnapshot("c")!.Conversation;
        Assert.Equal("Renamed", current.Title);
        Assert.Equal("Relay:b", current.ModelId);
        Assert.Equal(8192, reopened.ReadGenerationParameters("c").ContextWindow);
        Assert.False(reopened.ReadChatThinking("c").Enabled);
        var selected = reopened.ReadChatModels(current.ModelId).Configuration!;
        Assert.DoesNotContain(reopened.BuildTools("c", selected, false).Entries, t => t.Name == "memory_create");
        Assert.Contains(reopened.BuildTools("another", selected, false).Entries, t => t.Name == "memory_create");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueClaimUsesLastRetainedSendModelAndCannotWidenToolRestrictions(bool withdrawLast)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await release.Task.WaitAsync(token);
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a", "b"]));
        runtime.SetEnabledModels([new("Relay","a"), new("Relay","b")]);
        var initial = runtime.ReadChatModels("Relay:a").Configuration!;
        var first = await runtime.SendOrQueueAsync("c", "first", initial, Token);
        try
        {
            var sent = await server.NextRequestAsync(timeout.Token);
            Assert.Equal("a", JsonDocument.Parse(sent.Body).RootElement.GetProperty("model").GetString());
            Assert.Contains("memory_create", sent.Body);
            Assert.True(await runtime.ToggleChatPinAsync("c", false));
            Assert.False(await runtime.ToggleChatPinAsync("c", false));
            await runtime.SetChatToolGroupAsync("c", "memory", false);
            runtime.WriteComposerText("c", "next");
            Assert.True((await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", initial, Token)).Queued);
            await runtime.SelectConversationModelAsync(runtime.Store.ReadSnapshot("c")!.Conversation, new("Relay", "b"));
            await runtime.SetChatToolGroupAsync("c", "memory", true);
            var selected = runtime.ReadChatModels("Relay:b").Configuration!;
            Assert.True((await runtime.SendOrQueueAsync("c", "next", selected, Token)).Queued);
            await runtime.SelectConversationModelAsync(runtime.Store.ReadSnapshot("c")!.Conversation, new("Relay", "a"));
            var lastSend = await runtime.SendOrQueueAsync("c", "final", initial, Token);
            Assert.True(lastSend.Queued);
            if (withdrawLast)
                Assert.True(await runtime.Host.OpenConversation("c").RemoveQueuedAsync(lastSend.QueueId!));
        }
        finally { release.TrySetResult(); }
        await first.Run!.Completion.WaitAsync(timeout.Token);
        var second = await server.NextRequestAsync(timeout.Token);
        var expectedModel = withdrawLast ? "b" : "a";
        Assert.DoesNotContain("memory_create", second.Body);
        using var wire = JsonDocument.Parse(second.Body);
        Assert.Equal(expectedModel, wire.RootElement.GetProperty("model").GetString());
        var last = wire.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "user").Skip(1).ToArray();
        Assert.Equal(withdrawLast ? new[] { "next", "next" } : new[] { "next", "next", "final" },
            last.Select(m => m.GetProperty("content").GetString()));
        Assert.Equal("Relay:" + expectedModel, runtime.Store.ReadConversationModel("c"));
        Assert.Empty(await runtime.Host.OpenConversation("c").ReadQueueAsync());
    }

    [Fact]
    public async Task AutomaticTitleHonorsOptOutSelectedModelPromptAndExistingTitle()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        int calls = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            var content = Interlocked.Increment(ref calls) == 1 ? "response" : "Generated";
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var data = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content }, finish_reason = "stop" } } });
            await LoopbackProviderServer.WriteAsync(stream, $"data: {data}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["chat", "title"]));
        runtime.SetEnabledModels([new("Relay", "chat"), new("Relay", "title")]);
        var first = await runtime.SendAsync("c", "question", runtime.ReadChatModels("Relay:chat").Configuration!, token: Token);
        await first!.Completion.WaitAsync(timeout.Token);
        await server.NextRequestAsync(timeout.Token);
        Assert.True(runtime.AutoGenerateTitle);
        runtime.Settings.Update(root => root["titleGenerationEnabled"] = false);
        Assert.False(await runtime.GenerateChatTitleAsync("c", timeout.Token, automatic: true));
        runtime.Settings.Update(root =>
        {
            root["titleGenerationEnabled"] = true;
            root["titleGenerationModel"] = "Relay:title";
            root["titleGenerationPrompt"] = "Fixture prompt";
        });
        Assert.True(await runtime.GenerateChatTitleAsync("c", timeout.Token, automatic: true));
        var sent = await server.NextRequestAsync(timeout.Token);
        using var request = JsonDocument.Parse(sent.Body);
        Assert.Equal("title", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("Fixture prompt", request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("Generated", runtime.Store.ReadSnapshot("c")!.Conversation.Title);
        Assert.False(await runtime.GenerateChatTitleAsync("c", timeout.Token, automatic: true));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DrawerTitleUsesSelectedFirstExchangeAndNeverWinsAgainstManualRename()
    {
        Assert.Equal("Hello world", DesktopRuntime.InitialTitle(" \n Hello  \n world "));
        Assert.Equal(new string('a', 30) + "😀…", DesktopRuntime.InitialTitle(new string('a', 30) + "😀xx"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        int n = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            int call = Interlocked.Increment(ref n);
            if (call == 2) await release.Task.WaitAsync(token);
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var delta = new { content = call == 1 ? "answer" : "<think>hidden</think>Short Title" };
            var payload = JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason = "stop" } } });
            await LoopbackProviderServer.WriteAsync(stream, $"data: {payload}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay","a")]);
        var first = await runtime.SendAsync("c", "question", runtime.ReadChatModels("Relay:a").Configuration!, token: Token);
        await first!.Completion.WaitAsync(timeout.Token);
        await server.NextRequestAsync(timeout.Token);
        var original = runtime.Store.ReadSnapshot("c")!.Conversation;
        var pending = runtime.GenerateChatTitleAsync("c", timeout.Token);
        try
        {
            var sent = await server.NextRequestAsync(timeout.Token);
            var body = JsonDocument.Parse(sent.Body).RootElement;
            Assert.False(body.TryGetProperty("tools", out _));
            Assert.Contains("User: question\n\nAssistant: answer", body.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.True(await runtime.RenameChatAsync(original, "Manual", Token));
        }
        finally { release.TrySetResult(); }
        Assert.False(await pending);
        Assert.Equal("Manual", runtime.Store.ReadSnapshot("c")!.Conversation.Title);
        Assert.True(await runtime.GenerateChatTitleAsync("c", timeout.Token));
        var graph = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal("Short Title", graph.Conversation.Title);
        Assert.Equal(original.LastUpdated, graph.Conversation.LastUpdated);
        Assert.Single(graph.Runs);
        Assert.Equal(2, graph.Messages.Count);
    }

    [Theory]
    [InlineData(ProviderProtocol.Gemini, "googleSearchEnabled", "google_search")]
    [InlineData(ProviderProtocol.Gemini, "codeExecutionEnabled", "code_execution")]
    [InlineData(ProviderProtocol.OpenAiResponses, "openAiWebSearchEnabled", "web_search")]
    public async Task HostedOptionsRespectConversationAndProtocol(ProviderProtocol protocol, string key, string wire)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var selected = new OpenAiChatConfiguration(new Uri("https://fixture.example"), "m", protocol: protocol);
        await runtime.SetChatSwitchAsync("c", key, true);
        Assert.Contains(wire, runtime.BuildTools("c", selected, false).Hosted.ToJsonString());
        Assert.Empty(runtime.BuildTools("other", selected, false).Hosted);
        Assert.Empty(runtime.BuildTools("c", new(selected.Endpoint, "m"), false).Hosted);
        await runtime.SetChatSwitchAsync("c", key, false);
        Assert.Empty(runtime.BuildTools("c", selected, false).Hosted);
    }

    [Fact]
    public async Task QueueRemovalIsByIdEvenWhenTextMatchesAndNeverAffectsAnotherChat()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var queue = host.OpenConversation("c");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new JsonObjectPayload("""{"text":"same","images":["a","b"],"attachmentMeta":"{\"items\":[{\"type\":\"pdf\"}]}"}""");
        var first = await queue.SendOrQueuePreparedAsync(input, _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), async () =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Token);
                return null;
            }, Token);
        await entered.Task.WaitAsync(Token);
        try
        {
            // The idle send stays hidden while its preparation runs.
            Assert.Empty(await queue.ReadQueueAsync());
            Assert.False(await queue.RemoveQueuedAsync(first.QueueId!));
            var second = await queue.SendOrQueueAsync(input, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), Token);
            var third = await queue.SendOrQueueAsync(input, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), Token);
            var rows = await queue.ReadQueueAsync();
            Assert.Equal(2, rows.Length);
            Assert.Equal(1, rows[0].AttachmentCount);
            Assert.Equal(second.QueueId, rows[0].Id);
            Assert.Equal(third.QueueId, rows[1].Id);
            Assert.False(await host.OpenConversation("other").RemoveQueuedAsync(rows[0].Id));
            Assert.True(await queue.RemoveQueuedAsync(rows[0].Id));
            Assert.False(await queue.RemoveQueuedAsync(rows[0].Id));
            Assert.Equal(rows[1], Assert.Single(await queue.ReadQueueAsync()));
            Assert.True(await queue.RemoveQueuedAsync(rows[1].Id));
            Assert.Empty(await queue.ReadQueueAsync());
        }
        finally { release.TrySetResult(); }
    }
}
