using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ThinkingSettingsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultsAreReadOnlyLegacyValuesNormalizeAndPortableSettingsApply()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            Assert.Equal(new(), runtime.ReadThinkingOptions());
            Assert.False(File.Exists(paths.Settings));
            runtime.Settings.Update(root => { root["thinkingLevel"] = "budget:8192"; root["openAiServiceTier"] = "priority"; root["unrelated"] = 7; });
            Assert.Equal(new(true, "medium", true, 8192, false, "fast"), runtime.ReadThinkingOptions());
            runtime.ConfigureThinking(new(false, "xhigh", true, 16384, true, "ultrafast"));
            var captured = NativeSettingsArchive.Capture(JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject());
            Assert.Equal("xhigh", captured.Values["thinkingLevel"]!.GetValue<string>());
            var restored = new JsonObject();
            NativeSettingsArchive.Apply(restored, captured, true, id => id);
            Assert.False(restored["thinkingEnabled"]!.GetValue<bool>());
            Assert.Equal(16384, restored["thinkingBudgetTokens"]!.GetValue<int>());
            Assert.Equal("ultrafast", restored["openAiServiceTier"]!.GetValue<string>());
            Assert.Equal(7, runtime.Settings.Read().Element.GetProperty("unrelated").GetInt32());
            var before = runtime.Settings.Read();
            foreach (var invalid in new[] { new DesktopThinkingOptions(Effort: "wrong"), new(BudgetTokens: 0), new(ServiceTier: "priority") })
                Assert.Throws<ArgumentException>(() => runtime.ConfigureThinking(invalid));
            Assert.Equal(before, runtime.Settings.Read());
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(new(false, "xhigh", true, 16384, true, "ultrafast"), reopened.ReadThinkingOptions());
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat, "qwen3.8-max", true, false, "high", "reasoning_effort", "xhigh")]
    [InlineData(ProviderProtocol.OpenAiChat, "qwen3.8-flash", false, true, "high", "reasoning_effort", "none")]
    [InlineData(ProviderProtocol.OpenAiResponses, "relay-model", true, false, "high", "reasoning", "high")]
    [InlineData(ProviderProtocol.Anthropic, "claude-sonnet-5", false, false, "high", "thinking", "disabled")]
    [InlineData(ProviderProtocol.Anthropic, "claude-sonnet-4-5", true, true, "high", "thinking", "enabled")]
    [InlineData(ProviderProtocol.Gemini, "gemini-3-pro", true, false, "xhigh", "generationConfig", "HIGH")]
    [InlineData(ProviderProtocol.Ollama, "model", false, false, "medium", "think", "False")]
    [InlineData(ProviderProtocol.Ollama, "gpt-oss:20b", true, false, "minimal", "think", "low")]
    public async Task CapturedControlsReachActualLoopbackRequests(ProviderProtocol protocol, string model, bool enabled, bool budget,
        string effort, string property, string expected)
    {
        await using var server = Server(protocol);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureThinking(new(enabled, effort, budget, 8192, true, "flex"));
        var result = await (await runtime.SendAsync("c", "question", new(server.Endpoint, model, protocol: protocol), token: Token))!.Completion.WaitAsync(Token);
        Assert.Null(result.Error);
        using var request = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        var body = request.RootElement;
        string actual = protocol switch
        {
            ProviderProtocol.OpenAiResponses => body.GetProperty(property).GetProperty("effort").GetString()!,
            ProviderProtocol.Anthropic => body.GetProperty(property).GetProperty("type").GetString()!,
            ProviderProtocol.Gemini => body.GetProperty(property).GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString()!,
            _ => body.GetProperty(property).ToString()
        };
        Assert.Equal(expected, actual);
        if (protocol == ProviderProtocol.OpenAiResponses)
        {
            Assert.Equal("auto", body.GetProperty("reasoning").GetProperty("summary").GetString());
            Assert.Equal("flex", body.GetProperty("service_tier").GetString());
        }
        else Assert.False(body.TryGetProperty("service_tier", out _));
        if (protocol == ProviderProtocol.Anthropic && enabled)
        {
            Assert.Equal(8192, body.GetProperty("thinking").GetProperty("budget_tokens").GetInt32());
            Assert.True(body.GetProperty("max_tokens").GetInt32() > 8192);
        }
    }

    [Theory]
    [InlineData("https://dashscope-intl.aliyuncs.com/v1/chat/completions", "qwen-plus", "enable_thinking", true)]
    [InlineData("https://api.groq.com/openai/v1/chat/completions", "qwen/qwen3.6-27b", "reasoning_effort", "default")]
    [InlineData("https://api.groq.com/openai/v1/chat/completions", "qwen/qwen3.8-27b", "reasoning_effort", "high")]
    [InlineData("https://api.openai.com/v1/chat/completions", "gpt", "reasoning_effort", "xhigh")]
    public void KnownEndpointMappingIsPureAndNeverContactsTarget(string endpoint, string model, string field, object expected)
    {
        var configuration = new OpenAiChatConfiguration(new(endpoint), model);
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(Effort: "xhigh"), true);
        Assert.Equal(expected.ToString(), options[field]!.ToString(), ignoreCase: true);
        Assert.Equal(0, options["service_tier"] is null ? 0 : 1);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat, "https://dashscope.aliyuncs.com/v1/chat/completions", "qwq-plus", "medium")]
    [InlineData(ProviderProtocol.OpenAiChat, "https://api.groq.com/openai/v1/chat/completions", "openai/gpt-oss-120b", "medium")]
    [InlineData(ProviderProtocol.Ollama, "http://127.0.0.1:1/chat", "gpt-oss:20b", "medium")]
    [InlineData(ProviderProtocol.Anthropic, "http://127.0.0.1:1/chat", "claude-mythos-5", "medium")]
    [InlineData(ProviderProtocol.Anthropic, "http://127.0.0.1:1/chat", "claude-opus-5", "xhigh")]
    public void ImpossibleOffSettingsFailLocally(ProviderProtocol protocol, string endpoint, string model, string effort)
    {
        var configuration = new OpenAiChatConfiguration(new(endpoint), model, protocol: protocol);
        Assert.Throws<ArgumentException>(() => configuration.ApplyGenerationControls(new(), new(false, effort), true));
    }

    [Theory]
    [InlineData("priority", "gpt-4o", true, "fast")]
    [InlineData("scale", "gpt-4o", true, "default")]
    [InlineData("ultrafast", "gpt-5.6-sol", true, "ultrafast")]
    [InlineData("ultrafast", "gpt-4o", true, "fast")]
    [InlineData("flex", "gpt-4o", true, "default")]
    [InlineData("fast", "o1", true, "default")]
    [InlineData("ultrafast", "unknown", true, "ultrafast")]
    [InlineData("ultrafast", "o1", false, "ultrafast")]
    public void TierMappingKeepsStoredChoiceAndUsesOnlyOfficialSupportTable(string tier, string model, bool official, string expected) =>
        Assert.Equal(expected, OpenAiChatConfiguration.MappedServiceTier(tier, model, official));

    [Fact]
    public void UnknownChatRelayAndExplicitNativeOptionsRemainUnchanged()
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/chat"), "unknown");
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(), true);
        Assert.Empty(options);
        options["reasoning_effort"] = "low";
        configuration.ApplyGenerationControls(options, new(Effort: "max"), true);
        Assert.Equal("low", options["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolContinuationFreezesControlsWhileNextRunSeesNewPreferences()
    {
        int calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            if (Interlocked.Increment(ref calls) == 1)
            {
                await release.Task.WaitAsync(token);
                await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"list_memory_files\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n", token);
            }
            else await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "qwen3.8-max");
        runtime.ConfigureThinking(new(Effort: "low"));
        var run = await runtime.SendAsync("c", "first", configuration, token: Token);
        await server.NextRequestAsync(Token);
        runtime.ConfigureThinking(new(Enabled: false)); release.SetResult();
        Assert.Null((await run!.Completion.WaitAsync(Token)).Error);
        using var continuation = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("low", continuation.RootElement.GetProperty("reasoning_effort").GetString());
        await (await runtime.SendAsync("c", "next", configuration, token: Token))!.Completion.WaitAsync(Token);
        using var next = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("none", next.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Theory]
    [InlineData("claude-sonnet-5")]
    [InlineData("claude-opus-5")]
    [InlineData("claude-sonnet-4-6")]
    public void AdaptiveFamiliesDoNotBecomeManualWhenGlobalBudgetIsEnabled(string model)
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/messages"), model, protocol: ProviderProtocol.Anthropic);
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(Effort: "high", BudgetEnabled: true, BudgetTokens: 8192), true);
        Assert.Equal("adaptive", options["thinking"]!["type"]!.GetValue<string>());
        Assert.Null(options["thinking"]!["budget_tokens"]);
        Assert.Equal("high", options["output_config"]!["effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("claude-sonnet-4-5")]
    [InlineData("claude-3-5-sonnet-20241022")]
    public void LegacyThinkingOffOmitsCurrentDisabledShape(string model)
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/messages"), model, protocol: ProviderProtocol.Anthropic);
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(Enabled: false), true);
        Assert.False(options.ContainsKey("thinking"));
        Assert.False(options.ContainsKey("output_config"));
    }

    [Fact]
    public void ExplicitResponsesTierAliasNormalizesWithoutChangingItsSelectedPriority()
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/responses"), "model", protocol: ProviderProtocol.OpenAiResponses);
        var options = new JsonObject { ["service_tier"] = "priority" };
        configuration.ApplyGenerationControls(options, new(ServiceTierEnabled: true, ServiceTier: "flex"), true);
        Assert.Equal("fast", options["service_tier"]!.GetValue<string>());
    }

    private static LoopbackProviderServer Server(ProviderProtocol protocol) => new(async (stream, token) =>
    {
        await LoopbackProviderServer.HeadersAsync(stream, token);
        string data = protocol switch
        {
            ProviderProtocol.OpenAiResponses => "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"r\",\"status\":\"completed\",\"output\":[]}}\n\n",
            ProviderProtocol.Anthropic => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":0}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
            ProviderProtocol.Gemini => "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"answer\"}]},\"finishReason\":\"STOP\"}]}\n\n",
            ProviderProtocol.Ollama => "{\"message\":{\"role\":\"assistant\",\"content\":\"answer\"},\"done\":true,\"done_reason\":\"stop\"}\n",
            _ => "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
        };
        await LoopbackProviderServer.WriteAsync(stream, data, token);
    });
}
