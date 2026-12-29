using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class GenerationParametersTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DraftEditorsCannotReplaceNewerValuesOrOverwriteTheFirstAdmittedTurn()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var old = runtime.EditGenerationParameters("draft", null);
        var latest = runtime.EditGenerationParameters("draft", null);
        await latest.SaveAsync(new(8192));
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.SaveAsync(new(4096)));
        Assert.Equal(8192, runtime.ReadGenerationParameters("draft").ContextWindow);
        var admitted = runtime.EditGenerationParameters("draft", null);
        await using var server = Server();
        await (await runtime.SendAsync("draft", "question", new OpenAiChatConfiguration(server.Endpoint, "model"),
            token: Token))!.Completion.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admitted.SaveAsync(new(16384)));
        Assert.Equal(8192, runtime.ReadGenerationParameters("draft").ContextWindow);
    }

    [Fact]
    public async Task PersistedEditsKeepOtherSettingsAndRejectAReplacementModelOrDeletedConversation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await using var server = Server();
        await (await runtime.SendAsync("chat", "question", new OpenAiChatConfiguration(server.Endpoint, "model"),
            token: Token))!.Completion.WaitAsync(Token);
        var old = runtime.EditGenerationParameters("chat", null);
        runtime.Store.PatchConversationSettings("chat", new JsonObject { ["future"] = "保留" }, 1);
        await old.SaveAsync(new(8192));
        Assert.Equal("保留", runtime.Store.ReadConversationSettings("chat")!["future"]!.GetValue<string>());
        var stale = runtime.EditGenerationParameters("chat", null);
        runtime.Store.SetConversationGenerationParameters("chat", new(12288), 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.SaveAsync(new(16384)));
        Assert.Equal(12288, runtime.ReadGenerationParameters("chat").ContextWindow);
        var priorModel = runtime.EditGenerationParameters("chat", null);
        runtime.Store.PatchConversationSettings("chat", new(), 3, expected: runtime.Store.ReadChatHeader("chat"), model: "new-model");
        await Assert.ThrowsAsync<InvalidOperationException>(() => priorModel.SaveAsync(new(16384)));
        var removed = runtime.EditGenerationParameters("chat", null);
        Assert.True(runtime.Store.DeleteConversation(runtime.Store.ReadChatHeader("chat")!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => removed.SaveAsync(new(4096)));
        Assert.Null(runtime.Store.ReadChatHeader("chat"));
        Assert.Equal(new GenerationParameters(), runtime.ReadGenerationParameters("chat"));
    }

    [Theory]
    [InlineData("{\"temperature\":2.1}")]
    [InlineData("{\"topP\":-0.1}")]
    [InlineData("{\"frequencyPenalty\":-3}")]
    [InlineData("{\"presencePenalty\":3}")]
    [InlineData("{\"maxTokens\":0}")]
    [InlineData("{\"contextWindow\":1.5}")]
    [InlineData("{\"temperature\":\"1\"}")]
    public void InvalidValuesFailClosed(string json) => Assert.Throws<InvalidDataException>(() => GenerationParameters.Read(JsonDocument.Parse(json).RootElement));

    [Theory]
    [InlineData(4, 4096)]
    [InlineData(32, 32768)]
    [InlineData(3000, 4096)]
    [InlineData(int.MaxValue, 1048576)]
    public void ContextLegacyNormalizationMatchesPresets(int value, int expected) => Assert.Equal(expected, GenerationParameters.NormalizeContext(value));

    [Theory]
    [InlineData(0, 262144)]
    [InlineData(1, 4096)]
    [InlineData(32, 32768)]
    [InlineData(101, 4096)]
    [InlineData(2000000, 1048576)]
    public async Task GlobalBudgetUsesTheSameLegacyMigrationAndBounds(int stored, int expected)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["contextTokenBudget"] = stored);
        Assert.Equal(expected, runtime.ReadGenerationDefaults().ContextWindow);
        var usage = await runtime.EstimateContextAsync("draft", new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/test"), "model"), Token);
        Assert.Equal(expected, usage.TokenBudget);
    }

    [Fact]
    public async Task DraftSurvivesAdmissionSavePreservesOtherFieldsAndResetOnlyClearsSixValues()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Settings.Update(root => { root["shellEnabled"] = false; root["defaultTemperature"] = .8; root["defaultTopP"] = .7; });
            var before = runtime.Settings.Read();
            var parameters = new GenerationParameters(8192, .3, 2048, .6, -.2, .4);
            await runtime.SetGenerationParametersAsync("c", parameters, Token);
            Assert.Null(runtime.Store.ReadSnapshot("c")); Assert.Equal(parameters, runtime.ReadGenerationParameters("c"));
            Assert.Equal(.8, runtime.ReadGenerationDefaults().Temperature); Assert.Equal(262144, runtime.ReadGenerationDefaults().ContextWindow);
            await using var server = Server();
            await (await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"), token: Token))!.Completion.WaitAsync(Token);
            Assert.Equal(parameters, runtime.ReadGenerationParameters("c"));
            Assert.Equal(before, runtime.Settings.Read());
            var payload = runtime.Store.ReadSnapshot("c")!.Conversation.Payload;
            Assert.True(payload.Element.TryGetProperty("systemPromptId", out _));
            runtime.Store.SetConversationGenerationParameters("c", new(), 20);
            Assert.Equal(new GenerationParameters(), runtime.ReadGenerationParameters("c"));
            Assert.True(runtime.Store.ReadSnapshot("c")!.Conversation.Payload.Element.TryGetProperty("systemPromptId", out _));
            Assert.Equal(before, runtime.Settings.Read());
            await runtime.SetGenerationParametersAsync("c", parameters, Token);
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(new GenerationParameters(8192, .3, 2048, .6, -.2, .4), reopened.ReadGenerationParameters("c"));
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat)]
    [InlineData(ProviderProtocol.OpenAiResponses)]
    [InlineData(ProviderProtocol.Anthropic)]
    [InlineData(ProviderProtocol.Gemini)]
    [InlineData(ProviderProtocol.Ollama)]
    public async Task OverridesReachTheActualProtocolPayloadAndReplaceNestedDefaults(ProviderProtocol protocol)
    {
        await using var server = Server(protocol);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await runtime.SetGenerationParametersAsync("c", new(8192, .3, 2048, .6, -.2, .4), Token);
        var options = protocol switch
        {
            ProviderProtocol.Gemini => "{\"generationConfig\":{\"temperature\":1.8,\"topP\":0.9,\"maxOutputTokens\":100,\"frequencyPenalty\":1,\"presencePenalty\":1}}",
            ProviderProtocol.Ollama => "{\"options\":{\"temperature\":1.8,\"top_p\":0.9,\"num_predict\":100}}",
            ProviderProtocol.OpenAiResponses => "{\"max_output_tokens\":100}",
            _ => "{}"
        };
        var config = new OpenAiChatConfiguration(server.Endpoint, "model", options: new(options), protocol: protocol);
        var result = await (await runtime.SendAsync("c", "question", config, token: Token))!.Completion.WaitAsync(Token);
        Assert.Null(result.Error);
        var request = await server.NextRequestAsync(Token);
        using var document = JsonDocument.Parse(request.Body);
        var body = document.RootElement;
        var owner = protocol == ProviderProtocol.Gemini ? body.GetProperty("generationConfig") : protocol == ProviderProtocol.Ollama ? body.GetProperty("options") : body;
        Assert.Equal(.3, owner.GetProperty("temperature").GetDouble());
        Assert.Equal(.6, owner.GetProperty(protocol == ProviderProtocol.Gemini ? "topP" : "top_p").GetDouble());
        string max = protocol switch { ProviderProtocol.Gemini => "maxOutputTokens", ProviderProtocol.Ollama => "num_predict", ProviderProtocol.OpenAiResponses => "max_output_tokens", _ => "max_tokens" };
        Assert.Equal(2048, owner.GetProperty(max).GetInt32());
        if (protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.Gemini)
        {
            Assert.Equal(-.2, owner.GetProperty(protocol == ProviderProtocol.Gemini ? "frequencyPenalty" : "frequency_penalty").GetDouble());
            Assert.Equal(.4, owner.GetProperty(protocol == ProviderProtocol.Gemini ? "presencePenalty" : "presence_penalty").GetDouble());
        }
        else Assert.False(owner.TryGetProperty("frequency_penalty", out _));
    }

    [Theory]
    [InlineData("temperature", 3)]
    [InlineData("topP", -1)]
    [InlineData("maxTokens", 1.5)]
    [InlineData("maxTokens", 2147483648d)]
    [InlineData("presencePenalty", double.NaN)]
    [InlineData("frequencyPenalty", double.PositiveInfinity)]
    [InlineData("contextWindow", 8192)]
    [InlineData("unknown", 1)]
    public async Task InvalidDefaultSettingCannotPublishAnyMutation(string field, double value)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var before = runtime.Settings.Read();
        Assert.ThrowsAny<Exception>(() => runtime.ConfigureGenerationDefault(field, value));
        Assert.Equal(before, runtime.Settings.Read());
        Assert.False(File.Exists(runtime.Paths.Settings));
    }

    [Fact]
    public async Task GlobalDefaultsPersistIndividuallyReachRequestsAndResetWithoutChangingContextOrConversation()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var server = Server();
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "model");
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Settings.Update(root => { root["contextTokenBudget"] = 8192; root["unrelated"] = "keep"; });
            runtime.ConfigureGenerationDefault("temperature", .4);
            runtime.ConfigureGenerationDefault("maxTokens", 2048);
            runtime.ConfigureGenerationDefault("topP", .7);
            runtime.ConfigureGenerationDefault("frequencyPenalty", -.2);
            runtime.ConfigureGenerationDefault("presencePenalty", .3);
            Assert.Equal(new GenerationParameters(8192, .4, 2048, .7, -.2, .3), runtime.ReadGenerationDefaults());
            await (await runtime.SendAsync("defaults", "first", configuration, token: Token))!.Completion.WaitAsync(Token);
            using var wire = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
            Assert.Equal(.4, wire.RootElement.GetProperty("temperature").GetDouble());
            Assert.Equal(2048, wire.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.Equal(.7, wire.RootElement.GetProperty("top_p").GetDouble());
            Assert.Equal(-.2, wire.RootElement.GetProperty("frequency_penalty").GetDouble());
            Assert.Equal(.3, wire.RootElement.GetProperty("presence_penalty").GetDouble());
            await runtime.SetGenerationParametersAsync("defaults", new(Temperature: .9), Token);
            runtime.ConfigureGenerationDefault("temperature", .2);
            await (await runtime.SendAsync("defaults", "second", configuration, token: Token))!.Completion.WaitAsync(Token);
            using var overridden = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
            Assert.Equal(.9, overridden.RootElement.GetProperty("temperature").GetDouble());
            var graph = runtime.Store.ReadSnapshot("defaults")!;
            foreach (string field in GenerationParameters.Fields.Where(field => field != "contextWindow")) runtime.ConfigureGenerationDefault(field, null);
            Assert.Equal(new GenerationParameters(8192), runtime.ReadGenerationDefaults());
            Assert.Equal("keep", runtime.Settings.Read().Element.GetProperty("unrelated").GetString());
            var after = runtime.Store.ReadSnapshot("defaults")!;
            Assert.Equal(graph.Conversation, after.Conversation); Assert.Equal(graph.Messages, after.Messages); Assert.Equal(graph.Runs, after.Runs);
            await (await runtime.SendAsync("reset", "third", configuration, token: Token))!.Completion.WaitAsync(Token);
            using var reset = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
            foreach (string field in new[] { "temperature", "max_tokens", "top_p", "frequency_penalty", "presence_penalty" })
                Assert.False(reset.RootElement.TryGetProperty(field, out _));
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(new GenerationParameters(8192), reopened.ReadGenerationDefaults());
        Assert.Equal(.9, reopened.ReadGenerationParameters("defaults").Temperature);
    }

    private static LoopbackProviderServer Server(ProviderProtocol protocol = ProviderProtocol.OpenAiChat) => new(async (stream, token) =>
    {
        await LoopbackProviderServer.HeadersAsync(stream, token);
        string data = protocol switch
        {
            ProviderProtocol.Anthropic => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":0}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
            ProviderProtocol.Gemini => "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"answer\"}]},\"finishReason\":\"STOP\"}]}\n\n",
            ProviderProtocol.Ollama => "{\"message\":{\"role\":\"assistant\",\"content\":\"answer\"},\"done\":true,\"done_reason\":\"stop\"}\n",
            ProviderProtocol.OpenAiResponses => OpenAiResponsesTests.AnswerResponse(),
            _ => "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
        };
        await LoopbackProviderServer.WriteAsync(stream, data, token);
    });
}
