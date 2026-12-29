using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderCasesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EverySharedCaseCompilesStreamsAndSettlesOnce()
    {
        using var resource = typeof(ProviderCasesTests).Assembly.GetManifestResourceStream("provider-cases-v1.json");
        using var document = await JsonDocument.ParseAsync(resource!, cancellationToken: Token);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        var cases = root.GetProperty("cases").EnumerateArray().ToArray();
        Assert.Equal(new[] { "account.instructions", "account.prefix", "chat.off", "chat.older", "chat.route", "chat.tail",
            "relay.off", "relay.route", "relay.tool", "responses.dual", "responses.legacy", "responses.zero" },
            cases.Select(c => Text(c, "id")).Order(StringComparer.Ordinal));
        var streams = root.GetProperty("streams");
        Assert.Equal(streams.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal),
            cases.Select(c => Text(c, "stream")).Distinct().Order(StringComparer.Ordinal));
        foreach (var item in cases)
            await VerifyAsync(item, streams.GetProperty(Text(item, "stream")), Text(root, "session"), Text(root, "prompt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedCacheSwitchSurvivesCatalogEditRenameRestartAndConcurrentCompilations(bool enabled)
    {
        const string model = "route/gpt-6.2-sol";
        var paths = DesktopRuntimeTests.Paths();
        var vault = new MemoryProviderKeyVault();
        await using (var runtime = new DesktopRuntime(paths, providerVault: vault))
        {
            runtime.Settings.Update(root =>
            {
                root["customProviders"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Imported", ["protocol"] = "openai", ["anthropicCacheEnabled"] = enabled
                });
                root["providerBaseUrls"] = new JsonObject { ["Imported"] = "https://example.invalid/v1" };
            });
            runtime.SetProviderModels("Imported", [model]);
            runtime.SetEnabledModels([new("Imported", model)]);
            runtime.SelectProviderModel(new("Imported", model));
            runtime.SaveProviderDraft("Imported",
                new("Renamed", ProviderProtocol.OpenAiResponses, "https://other.invalid/v1", false, []), [], null);
        }
        await using var reopened = new DesktopRuntime(paths, providerVault: vault);
        reopened.RefreshProviderBindings();
        var config = Assert.IsType<OpenAiChatConfiguration>(reopened.ActiveConfiguration)
            .WithSystemPrompt(_ => ValueTask.FromResult<string?>("guide")).WithContextBudget(4096);
        await Task.WhenAll(new[] { "session-a", "session-b" }.Select(async session =>
        {
            var request = await OpenAiChatContext.CompileAsync(History(session, false), "user", config, Token);
            var body = request.Payload;
            Assert.Equal(model, Text(body, "model"));
            Assert.Equal(enabled ? "developer" : "system", Text(body.GetProperty("input")[0], "role"));
            Assert.Equal(enabled ? session : null,
                body.TryGetProperty("prompt_cache_key", out var key) ? key.GetString() : null);
        }));
    }

    [Fact]
    public async Task ManualConnectionsOtherCatalogOwnersAndExplicitOptionsKeepTheirOwnDefaults()
    {
        var manual = new OpenAiChatConfiguration(new Uri("https://example.invalid/v1/chat/completions"), "gpt-6.2-sol");
        var other = Assert.Single(DesktopProviderCatalog.Read(new JsonObject { ["selectedModel"] = "Groq:gpt-6.2-sol" }));
        foreach (var config in new[] { manual, other.CreateConfiguration() })
        {
            var bound = config.WithSystemPrompt(_ => ValueTask.FromResult<string?>("guide"));
            var request = await OpenAiChatContext.CompileAsync(History("session", false), "user", bound, Token);
            Assert.False(request.Payload.TryGetProperty("prompt_cache_key", out _));
            Assert.Equal("system", Text(request.Payload.GetProperty("messages")[0], "role"));
        }
        var official = Assert.Single(DesktopProviderCatalog.Read(new JsonObject { ["selectedModel"] = "OpenAI:gpt-6.2-sol" }));
        var pinned = official.CreateConfiguration().WithOptions(new JsonObjectPayload("""{"prompt_cache_key":"pinned"}"""), false);
        var explicitRequest = await OpenAiChatContext.CompileAsync(History("session", false), "user", pinned, Token);
        Assert.Equal("pinned", Text(explicitRequest.Payload, "prompt_cache_key"));
    }

    private static async Task VerifyAsync(JsonElement item, JsonElement stream, string session, string prompt)
    {
        var frames = string.Concat(stream.GetProperty("frames").EnumerateArray().Select(frame =>
            "data: " + (frame.ValueKind == JsonValueKind.String ? frame.GetString() : JsonSerializer.Serialize(frame)) + "\n\n"));
        await using var server = new LoopbackProviderServer(async (connection, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(connection, token);
            await LoopbackProviderServer.WriteAsync(connection, frames, token, fragment: 3);
        });
        var baseUrl = new Uri(server.Endpoint, "/v1").AbsoluteUri;
        var config = Configuration(item, baseUrl).WithSystemPrompt(_ => ValueTask.FromResult<string?>(prompt));
        var tool = item.GetProperty("tool").GetBoolean();
        var request = await OpenAiChatContext.CompileAsync(History(session, tool), tool ? "r1" : "user", config, Token);
        using var http = new HttpClient();
        var receipts = new List<ProviderTokenUsage>();
        var client = new OpenAiChatClient(http)
        {
            RecordUsage = (_, usage) => receipts.Add(ProviderTokenUsage.FromOpenAiUsage(usage!.Value))
        };
        var events = new List<ProviderStreamEvent>();
        await foreach (var next in client.StreamAsync(request, Token)) events.Add(next);
        var expected = stream.GetProperty("expected");
        Assert.IsType<ProviderStreamEvent.Completed>(Assert.Single(events,
            e => e is ProviderStreamEvent.Completed or ProviderStreamEvent.Failed));
        Assert.Equal(Text(expected, "text"), Assert.Single(events.OfType<ProviderStreamEvent.TextDelta>()).Text);
        var usage = ProviderTokenUsage.FromOpenAiUsage(Assert.Single(events.OfType<ProviderStreamEvent.Usage>()).Data);
        Assert.Equal(usage, Assert.Single(receipts));
        Assert.Equal(expected.GetProperty("input").GetInt64(), usage.InputTokenCount);
        Assert.Equal(expected.GetProperty("cached").GetInt64(), usage.CachedInputTokenCount);
        Assert.Equal(expected.GetProperty("written").GetInt64(), usage.CacheWriteInputTokenCount);
        Assert.Equal(expected.GetProperty("uncached").GetInt64(), usage.UncachedInputTokenCount);
        Assert.Equal(expected.GetProperty("output").GetInt64(), usage.OutputTokenCount);
        Assert.Equal(expected.GetProperty("total").GetInt64(), usage.TotalTokenCount);

        Assert.Equal(1, server.RequestCount);
        var wire = await server.NextRequestAsync(Token);
        Assert.Equal(config.ResponsesApi ? "/v1/responses" : "/v1/chat/completions", wire.Target);
        Assert.Equal(Text(item, "provider") == "account" ? session : null, wire.Headers.GetValueOrDefault("session-id"));
        using var document = JsonDocument.Parse(wire.Body);
        var body = document.RootElement;
        Assert.Equal(Text(item, "model"), Text(body, "model"));
        Assert.Equal(item.GetProperty("cache").GetBoolean() ? session : null,
            body.TryGetProperty("prompt_cache_key", out var key) ? key.GetString() : null);
        var messages = body.GetProperty(config.ResponsesApi ? "input" : "messages").EnumerateArray().ToArray();
        var role = Text(item, "role");
        var instructions = role == "instructions";
        Assert.Equal(instructions ? "user" : role, Text(messages[0], "role"));
        Assert.Equal(instructions ? prompt : null, body.TryGetProperty("instructions", out var value) ? value.GetString() : null);
        Assert.Equal(instructions ? ["hello"] : new[] { prompt, "hello" },
            messages.Where(m => m.TryGetProperty("content", out _)).Select(m => Text(m, "content")));
        if (tool)
        {
            Assert.Equal("function_call", Text(messages[^2], "type"));
            Assert.Equal("function_call_output", Text(messages[^1], "type"));
            Assert.Equal("call_1", Text(messages[^2], "call_id"));
            Assert.Equal("call_1", Text(messages[^1], "call_id"));
            Assert.Equal("done", Text(messages[^1], "output"));
        }
    }

    private static OpenAiChatConfiguration Configuration(JsonElement item, string baseUrl)
    {
        var responses = Text(item, "protocol") switch
        {
            "responses" => true,
            "chat" => false,
            _ => throw new InvalidDataException()
        };
        var model = Text(item, "model");
        var owner = Text(item, "provider") switch
        {
            "account" => "ChatGPT Account",
            "relay" => "Relay",
            "openai" => "OpenAI",
            _ => throw new InvalidDataException()
        };
        var portable = new JsonObject
        {
            ["selectedModel"] = owner + ":" + model,
            ["providerBaseUrls"] = new JsonObject { [owner] = baseUrl },
            ["openAiResponsesApiEnabled"] = responses
        };
        if (owner == "Relay")
            portable["customProviders"] = new JsonArray(new JsonObject
            {
                ["name"] = owner, ["protocol"] = "openai", ["responsesApiEnabled"] = responses,
                ["anthropicCacheEnabled"] = item.GetProperty("cache").GetBoolean()
            });
        var preset = Assert.Single(DesktopProviderCatalog.Read(portable));
        Assert.Equal(responses ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat, preset.Protocol);
        if (owner != "ChatGPT Account") return preset.CreateConfiguration();
        return new OpenAiChatConfiguration(preset.Endpoint!, preset.ModelId, protocol: preset.Protocol, apiModel: model)
        {
            AccountTransport = new(preset.Endpoint!, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()),
                _ => Task.FromResult(false), IsChatGptAccount: true, RetryRateLimit: false)
        };
    }

    private static DurableGraphSnapshot History(string session, bool tool)
    {
        StoredMessage Row(string id, string? parent, StoredMessageRole role, string json) =>
            new(id, session, parent, "run", 0, role, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(json));
        var messages = new List<StoredMessage> { Row("user", null, StoredMessageRole.User, """{"text":"hello"}""") };
        if (tool)
        {
            messages.Add(Row("a1", "user", StoredMessageRole.Model,
                """{"segments":[{"type":"tool","toolName":"read","toolCallId":"call_1","toolArgs":"{}"}]}"""));
            messages.Add(Row("r1", "a1", StoredMessageRole.User,
                """{"segments":[{"type":"tool","toolCallId":"call_1","toolResult":"done"}]}"""));
        }
        return new(new StoredConversation(session, "test", "model", 1, 1), [], messages, [], []);
    }

    private static string Text(JsonElement node, string name) => node.GetProperty(name).GetString()!;
}
