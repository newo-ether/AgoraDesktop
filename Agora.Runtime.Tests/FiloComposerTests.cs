using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloComposerTests
{
    private static async Task<JsonElement> Dispatch(FiloSession session, object command) =>
        JsonSerializer.SerializeToElement(await session.DispatchAsync(JsonSerializer.SerializeToElement(
            command, JsonSerializerOptions.Web), TestContext.Current.CancellationToken), JsonSerializerOptions.Web);

    private static void Configure(DesktopRuntime runtime, LoopbackProviderServer server)
    {
        string endpoint = server.Endpoint.GetLeftPart(UriPartial.Authority);
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, endpoint, false, ["a"]));
        runtime.SaveProvider(new("Responses", ProviderProtocol.OpenAiResponses, endpoint, false, ["b"]));
        runtime.SaveProvider(new("Gemini", ProviderProtocol.Gemini, endpoint, false, ["gemini-2.5-flash"]));
        runtime.SetEnabledModels([new("Relay", "a"), new("Responses", "b"), new("Gemini", "gemini-2.5-flash")]);
    }

    private static void AddPrompts(DesktopRuntime runtime) => runtime.Settings.Update(root =>
    {
        root["activeSystemPromptId"] = "alpha";
        root["systemPrompts"] = JsonNode.Parse("""
            [{"id":"alpha","title":"Default","content":"NATIVE_DEFAULT_PROMPT"},
             {"id":"beta","title":"Secondary","content":"NATIVE_SECOND_PROMPT with distinct extra system instructions. Only describe the response."}]
            """);
    });

    [Fact]
    public async Task NativePreviewUsesSameBudgetAndInventoryWithoutCreatingOrCallingProvider()
    {
        await using var server = new LoopbackProviderServer((_, _) => Task.CompletedTask);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime, server);
        AddPrompts(runtime);
        using var session = new FiloSession(runtime);
        const string op = "composer-preview", model = "Relay:a";
        var original = await Dispatch(session, new { op, model });
        Assert.Equal("alpha", original.GetProperty("activeSystemPromptId").GetString());
        Assert.Equal(2, original.GetProperty("prompts").GetArrayLength());
        Assert.DoesNotContain("NATIVE_", original.GetRawText());
        var baseline = await runtime.EstimateContextAsync("another-draft", runtime.ReadChatModels(model, true).Configuration!,
            TestContext.Current.CancellationToken);
        Assert.Equal(baseline.TokenBudget, original.GetProperty("contextWindow").GetInt32());
        Assert.Equal(baseline.EstimatedTokens, original.GetProperty("contextTokens").GetInt64());
        var patch = new { expectedModel = model, systemPromptId = "beta", parameters = new GenerationParameters(32768),
            shell = false, groups = new { ask_user = false } };
        var changed = await Dispatch(session, new { op, model, composer = patch });
        Assert.Equal(32768, changed.GetProperty("contextWindow").GetInt32());
        var sample = changed.GetProperty("contextBreakdown");
        Assert.Equal(0, sample.GetProperty("messageTokens").GetInt32());
        Assert.NotEqual(baseline.SystemTokens, sample.GetProperty("systemTokens").GetInt32());
        Assert.True(sample.GetProperty("toolTokens").GetInt32() < baseline.ToolTokens);
        Assert.Equal(changed.GetProperty("contextTokens").GetInt32(),
            sample.GetProperty("toolTokens").GetInt32() + sample.GetProperty("systemTokens").GetInt32());
        var stale = await Dispatch(session, new { op, model,
            composer = new { expectedModel = model, systemPromptId = "missing" } });
        Assert.Equal(2, stale.GetProperty("prompts").GetArrayLength());
        Assert.False(stale.TryGetProperty("contextBreakdown", out var omitted) && omitted.ValueKind != JsonValueKind.Null);
        Assert.Equal(original.GetRawText(), (await Dispatch(session, new { op, model })).GetRawText());
        Assert.Empty(runtime.ReadChatCatalog());
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task DescriptorsAndToolCatalogUseNativeModelPolicyAndOnlyPublicMetadata()
    {
        await using var server = new LoopbackProviderServer((_, _) => Task.CompletedTask);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime, server);
        using var session = new FiloSession(runtime);
        var list = (await Dispatch(session, new { op = "models" })).GetProperty("models");
        JsonElement Model(string id) => list.EnumerateArray().Single(m => m.GetProperty("id").GetString() == id);
        var ordinary = Model("Relay:a").GetProperty("composer");
        Assert.Equal(JsonValueKind.Null, ordinary.GetProperty("tier").ValueKind);
        Assert.Equal(JsonValueKind.Null, ordinary.GetProperty("nativeSearch").ValueKind);
        var responses = Model("Responses:b");
        Assert.Equal("openai", responses.GetProperty("composer").GetProperty("searchProvider").GetString());
        Assert.Contains(responses.GetProperty("serviceTiers").EnumerateArray(), t =>
            t.GetProperty("id").GetString() == "fast" && t.GetProperty("name").GetString() == "Fast");
        var google = Model("Gemini:gemini-2.5-flash").GetProperty("composer");
        Assert.False(google.GetProperty("googleSearch").GetBoolean());
        Assert.False(google.GetProperty("codeExecution").GetBoolean());
        Assert.Equal(JsonValueKind.Null, google.GetProperty("tier").ValueKind);
        var tools = await Dispatch(session, new { op = "composer-tools", model = "Relay:a" });
        Assert.Equal("Relay:a", tools.GetProperty("model").GetString());
        Assert.Contains(tools.GetProperty("groups").EnumerateArray(), g =>
            g.GetProperty("id").GetString() == "ask_user" && g.GetProperty("tools").GetArrayLength() > 0);
        Assert.DoesNotContain("inputSchema", tools.GetRawText());
        Assert.DoesNotContain(server.Endpoint.GetLeftPart(UriPartial.Authority), list.GetRawText());
        Assert.Empty(runtime.ReadChatCatalog());
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task DraftAppliesOnFirstProviderRequestAndWritesAreBoundedAtomicAndChatLocal()
    {
        var token = TestContext.Current.CancellationToken;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await finish.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime, server);
        using var session = new FiloSession(runtime);
        AddPrompts(runtime);
        var defaults = runtime.ReadGenerationDefaults();
        var parameters = new GenerationParameters(32768, 0.35, 2048, 0.92, -0.1, 0.7);
        var reset = new GenerationParameters();
        const string expectedModel = "Relay:a";
        var composer = new { expectedModel, systemPromptId = "beta", webSearch = false, shell = false, groups = new { ask_user = false }, parameters };
        var created = await Dispatch(session, new { op = "create", clientId = "draft-composer", text = "hello", model = expectedModel, composer });
        var id = created.GetProperty("session").GetProperty("id").GetString()!;
        Task<JsonElement> Settings(object value) => Dispatch(session, new { op = "settings", id, composer = value });
        try
        {
            using var first = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
            Assert.Contains("NATIVE_SECOND_PROMPT", first.RootElement.GetRawText());
            Assert.DoesNotContain("NATIVE_DEFAULT_PROMPT", first.RootElement.GetRawText());
            Assert.Equal("beta", runtime.ReadConversationSystemPromptId(id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, systemPromptId = "" }));
            Assert.Equal(0.35, first.RootElement.GetProperty("temperature").GetDouble());
            Assert.Equal(2048, first.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.DoesNotContain("\"name\":\"ask_user\"", first.RootElement.GetRawText());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, shell = true, parameters = reset }));
            Assert.False(runtime.ChatSwitch(id, "shellEnabled"));
        }
        finally { finish.TrySetResult(); }
        while (runtime.ReadGeneratingConversations().Contains(id)) await Task.Delay(15, token);
        Assert.Equal(parameters, runtime.ReadGenerationParameters(id));
        var page = (await Dispatch(session, new { op = "page", id })).GetProperty("runtime");
        Assert.Equal(32768, page.GetProperty("contextWindow").GetInt32());
        Assert.Equal("beta", page.GetProperty("composer").GetProperty("systemPromptId").GetString());
        var catalog = await Dispatch(session, new { op = "composer-preview", id, model = expectedModel });
        Assert.Equal(2, catalog.GetProperty("prompts").GetArrayLength());
        Assert.DoesNotContain("NATIVE_", catalog.GetRawText());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, systemPromptId = "missing", shell = true }));
        Assert.Equal("beta", runtime.ReadConversationSystemPromptId(id));
        Assert.False(runtime.ChatSwitch(id, "shellEnabled"));
        await Settings(new { expectedModel, systemPromptId = "" });
        Assert.Null(runtime.ReadConversationSystemPromptId(id));
        await Settings(new { expectedModel, systemPromptId = "alpha" });
        Assert.Equal("alpha", runtime.ReadConversationSystemPromptId(id));
        var sample = page.GetProperty("contextBreakdown");
        Assert.Equal(page.GetProperty("contextTokens").GetInt64(), new[] { "systemTokens", "toolTokens", "messageTokens" }
            .Sum(key => sample.GetProperty(key).GetInt64()));
        Assert.False(page.GetProperty("composer").GetProperty("webSearch").GetBoolean());
        Assert.Contains("ask_user", page.GetProperty("composer").GetProperty("disabledGroups").EnumerateArray().Select(g => g.GetString()));
        runtime.Store.PatchConversationSettings(id, new JsonObject
        {
            ["disabledToolGroups"] = new JsonArray("ask_user", "future_group"), ["unrelated"] = 7
        }, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, shell = true, nativeSearch = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, shell = true, groups = new { future_group = true } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Settings(new { expectedModel, parameters = new { topP = 0.1 } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Settings(new { expectedModel, parameters = new GenerationParameters(Temperature: 5) }));
        Assert.False(runtime.ChatSwitch(id, "shellEnabled"));
        await Settings(new { expectedModel, groups = new { ask_user = true }, webSearch = true, parameters = reset });
        Assert.Equal(reset, runtime.ReadGenerationParameters(id));
        Assert.True(runtime.ChatSwitch(id, "webSearchEnabled"));
        Assert.Equal(7, runtime.Store.ReadConversationSettings(id)!["unrelated"]!.GetValue<int>());
        Assert.Equal("[\"future_group\"]", runtime.Store.ReadConversationSettings(id)!["disabledToolGroups"]!.ToJsonString());
        await Dispatch(session, new { op = "settings", id, model = "Responses:b" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings(new { expectedModel, shell = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatch(session, new { op = "composer-tools", id, model = expectedModel }));
        await Settings(new { expectedModel = "Responses:b", nativeSearch = true });
        Assert.True(runtime.ChatSwitch(id, "openAiWebSearchEnabled"));
        Assert.False(runtime.ChatSwitch(id, "shellEnabled"));
        Assert.True(runtime.ShellEnabled);
        Assert.Equal(defaults, runtime.ReadGenerationDefaults());
    }
}
