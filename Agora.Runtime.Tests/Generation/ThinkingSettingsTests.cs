using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ThinkingSettingsTests
{
    [Theory]
    [InlineData(ThinkingProviderFamily.Anthropic, "claude-opus-4-7-20260416", false)]
    [InlineData(ThinkingProviderFamily.Anthropic, "anthropic/claude-opus-4.8", false)]
    [InlineData(ThinkingProviderFamily.Anthropic, "claude-fable-5.2", false)]
    [InlineData(ThinkingProviderFamily.Anthropic, "claude-opus-4-6", true)]
    [InlineData(ThinkingProviderFamily.Gemini, "models/gemini-3.1-pro-preview", false)]
    [InlineData(ThinkingProviderFamily.Gemini, "gemini-3-flash", false)]
    [InlineData(ThinkingProviderFamily.Gemini, "gemini-3.7-flash", false)]
    [InlineData(ThinkingProviderFamily.Gemini, "gemini-2.5-flash", true)]
    public void BudgetSupportFollowsModelGeneration(ThinkingProviderFamily family, string id, bool supported) =>
        Assert.Equal(supported, ModelThinkingCapabilities.ForModel(family, id).SupportsThinkingBudget);

    [Fact]
    public void DashScopeQwen4DoesNotCombineEffortAndNumericBudget()
    {
        var qwen = ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.Qwen, "qwen4-max");
        Assert.Equal(new[] { "low", "high", "xhigh" }, qwen.SupportedEfforts);
        var resolved = ThinkingResolution.Resolve(qwen, true, "high", true, 65536);
        Assert.Equal(65536, resolved.BudgetTokens);
        Assert.Null(resolved.Effort);
    }

    [Theory]
    [InlineData("kimi/kimi-k3")]
    [InlineData("Kimi-K3.1-Pro")]
    [InlineData("deepseek-v4.1-flash")]
    [InlineData("deepseek-v4-1-flash-261017")]
    public void DashScopeEffortDoesNotImplyBudget(string id)
    {
        var capability = ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.Qwen, id);
        Assert.False(capability.SupportsThinkingBudget);
        Assert.Equal(new[] { "low", "high", "max" }, capability.SupportedEfforts);
        Assert.True(ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.Qwen, "qwen-plus").SupportsThinkingBudget);
    }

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
    [InlineData(ProviderProtocol.Anthropic, "http://127.0.0.1:1/messages", "claude-opus-5-5", "max")]
    [InlineData(ProviderProtocol.OpenAiChat, "https://api.openai.com/v1/chat/completions", "gpt-6-astra", "max")]
    public void AlwaysOnModelsResolveToLowestValidSettingInsteadOfThrowing(ProviderProtocol protocol, string endpoint, string model, string effort)
    {
        var configuration = new OpenAiChatConfiguration(new(endpoint), model, protocol: protocol);
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(false, effort), true);
        if (protocol == ProviderProtocol.OpenAiChat && endpoint.Contains("dashscope", StringComparison.Ordinal))
        {
            Assert.True(options["enable_thinking"]!.GetValue<bool>());
        }
        else if (protocol == ProviderProtocol.OpenAiChat && endpoint.Contains("groq", StringComparison.Ordinal))
        {
            Assert.Equal("low", options["reasoning_effort"]!.GetValue<string>());
            Assert.False(options["include_reasoning"]!.GetValue<bool>());
        }
        else if (protocol == ProviderProtocol.Anthropic)
        {
            Assert.Equal("adaptive", options["thinking"]!["type"]!.GetValue<string>());
            Assert.Equal("low", options["output_config"]!["effort"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal("low", options["reasoning_effort"]!.GetValue<string>());
        }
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
    public void UnknownChatRelayIsPermissiveAndExplicitNativeOptionsRemainUnchanged()
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/chat"), "unknown");
        var controls = configuration.ControlsFor(new());
        Assert.True(controls.Thinking);
        Assert.True(controls.CanDisable);
        Assert.True(controls.Budget);
        Assert.Equal(DesktopThinkingOptions.Efforts, controls.Efforts);

        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(Effort: "high", BudgetEnabled: true, BudgetTokens: 2048), true);
        Assert.Equal("high", options["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(2048, options["thinking_budget"]!.GetValue<int>());

        var explicitOptions = new JsonObject { ["reasoning_effort"] = "low" };
        configuration.ApplyGenerationControls(explicitOptions, new(Effort: "max"), true);
        Assert.Equal("low", explicitOptions["reasoning_effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Qwen/Qwen4-35B-A3B-Q4_K_M.gguf", false, "off")]
    [InlineData("Qwen 4 35B A3B", true, "xhigh")]
    [InlineData("meta-models/Muse-Glimmer-1.5-30B", true, "xhigh")]
    public void SelfHostedTemplatesReceiveNativeLevels(string model, bool enabled, string expected)
    {
        foreach (var protocol in new[] { ProviderProtocol.OpenAiChat, ProviderProtocol.OpenAiResponses })
        {
            var config = new OpenAiChatConfiguration(new("http://127.0.0.1:1/v1/chat/completions"), model, protocol: protocol);
            var body = new JsonObject();
            config.ApplyGenerationControls(body, new(Enabled: enabled, Effort: "max"), true);
            Assert.Equal(expected, body["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
            Assert.Null(body["reasoning_effort"]);
            Assert.Null(body["thinking_budget"]);
        }
    }

    [Fact]
    public void Qwen38OnCompatibleRelayEmitsChatTemplateKwargsAndHonorsEffortVsBudget()
    {
        var chat = new OpenAiChatConfiguration(new("http://127.0.0.1:1/v1/chat/completions"), "Qwen/Qwen3.8-27B");
        var on = new JsonObject();
        chat.ApplyGenerationControls(on, new(Enabled: true, Effort: "high"), true);
        Assert.Equal("xhigh", on["reasoning_effort"]!.GetValue<string>());
        Assert.True(on["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("xhigh", on["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());

        var off = new JsonObject();
        chat.ApplyGenerationControls(off, new(Enabled: false, Effort: "high"), true);
        Assert.Equal("none", off["reasoning_effort"]!.GetValue<string>());
        Assert.False(off["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Null(off["chat_template_kwargs"]!["reasoning_effort"]);

        var budget = new JsonObject();
        chat.ApplyGenerationControls(budget, new(Enabled: true, Effort: "high", BudgetEnabled: true, BudgetTokens: 4096), true);
        Assert.False(budget.ContainsKey("reasoning_effort"));
        Assert.Equal(4096, budget["thinking_budget"]!.GetValue<int>());
        Assert.True(budget["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Null(budget["chat_template_kwargs"]!["reasoning_effort"]);
    }

    [Fact]
    public void IntrinsicCapabilityMatrixMatchesAndroidAcrossTransportsAndNormalizedIds()
    {
        ThinkingProviderFamily[] sharedFamilies =
        [
            ThinkingProviderFamily.OpenAiCompatible,
            ThinkingProviderFamily.OpenRouter,
            ThinkingProviderFamily.OpenAi,
            ThinkingProviderFamily.Anthropic,
            ThinkingProviderFamily.Gemini
        ];
        (string Id, bool Off, string Efforts, bool Budget, bool Sampling)[] rows =
        [
            ("gemini-4-neon", false, "low medium high xhigh", false, true),
            ("gemini-4-hydrogen", false, "low medium high xhigh", false, true),
            ("gemini-helium", false, "minimal low medium high xhigh", false, true),
            ("gemini-4-carbon", false, "low medium high", false, true),
            ("glm-5.3", false, "low high max", false, true),
            ("glm-5.3-flash", false, "low high max", false, true),
            ("glm-5.3-flashx", false, "low high max", false, true),
            ("glm-5.2", true, "high max", false, true),
            ("qwen3.8-27b", true, "low medium xhigh", true, true),
            ("qwen3.8-flash-next", true, "low medium xhigh", true, true),
            ("qwen3.8-flash", true, "low medium xhigh", true, true),
            ("qwen3.8-max-preview", true, "low medium xhigh", true, true),
            ("qwen3.8-omni-flash", true, "low medium xhigh", true, true),
            ("qwen3.8-2.4t-a95b", false, "low medium xhigh", true, true),
            ("deepseek-v4-flash", true, "low high max", false, true),
            ("deepseek-v4.1-pro", true, "low high max", false, true),
            ("kimi-k3", false, "low high max", false, true),
            ("kimi-k3.1-pro", false, "low high max", false, true),
            ("doubao-seed-2.1-pro", true, "low medium high", false, true),
            ("doubao-seed-evolving", true, "low medium high", false, true),
            ("minimax-m3.1-flash", false, "low medium high xhigh max", false, true),
            ("minimax-m3", true, "", false, true),
            ("gpt-6.1-sol", false, "low medium high xhigh max", false, true),
            ("gpt-6.1-terra", true, "none low medium high xhigh max", false, true),
            ("gpt-6.2-sol", false, "low medium high xhigh max", false, true),
            ("gpt-6.2-astra", false, "low medium high xhigh max", false, true),
            ("gpt-6.3-astra", false, "low medium high xhigh max", false, true),
            ("claude-opus-5.5", false, "low medium high xhigh max", false, false),
            ("claude-sonnet-5-5", false, "low medium high xhigh max", false, false),
            ("claude-fable-5.1", false, "low medium high xhigh max", false, false),
            ("claude-haiku-5.5", true, "low medium high xhigh max", false, false),
            ("gemini-4-argon", false, "low medium high", false, true),
            ("gemini-3.8-flash", false, "low medium high", false, true),
            ("gemini-3.6-flash", false, "minimal low medium high", false, true),
            ("gemini-3.5-flash", false, "minimal low medium high", false, true),
            ("gemini-3.5-flash-lite", false, "minimal low medium high", false, true),
            ("grok-4.7", false, "low medium high xhigh", false, true),
            ("grok-4.6", false, "low medium high xhigh", false, true),
            ("grok-4.5", false, "low medium high", false, true),
            ("step-5-preview", true, "low medium high", false, true),
            ("step-3.7-flash", true, "low medium high", false, true)
        ];

        foreach (var row in rows)
        {
            string[] expectedEfforts = row.Efforts.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var family in sharedFamilies)
            {
                string[] variants = [row.Id, $"Provider/{row.Id.ToUpperInvariant()}-261026", $"provider/{row.Id.Replace('.', '-')}-2026-10-26:latest"];
                foreach (var id in variants)
                {
                    var actual = ModelThinkingCapabilities.ForModel(family, id);
                    Assert.Equal(row.Off, actual.CanDisableThinking);
                    Assert.Equal(expectedEfforts, actual.Efforts);
                    Assert.Equal(row.Budget, actual.SupportsThinkingBudget);
                    Assert.Equal(row.Sampling, actual.SupportsSamplingParams);
                    if (row.Budget) Assert.False(actual.SupportsEffortWithBudget);
                }
            }
        }

        // Qwen endpoint retains its distinct off policy for kimi-k3 and qwen3.8-2.4t-a95b.
        foreach (string id in new[] { "kimi-k3", "qwen3.8-2.4t-a95b" })
        {
            Assert.True(ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.Qwen, id).CanDisableThinking);
            Assert.False(ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.OpenAiCompatible, id).CanDisableThinking);
        }

        // OpenAI Responses persistent reasoning for gpt-6.3-astra only.
        var persistentCap = ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.OpenAi, "gpt-6.3-astra", responsesApi: true);
        Assert.Contains(DesktopThinkingOptions.PersistentEffort, persistentCap.Efforts);
        Assert.DoesNotContain(DesktopThinkingOptions.PersistentEffort,
            ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.OpenAi, "gpt-6.3-astra", responsesApi: false).Efforts);
        Assert.DoesNotContain(DesktopThinkingOptions.PersistentEffort,
            ModelThinkingCapabilities.ForModel(ThinkingProviderFamily.OpenAiCompatible, "gpt-6.3-astra", responsesApi: true).Efforts);

        var persistentConfig = new OpenAiChatConfiguration(new("https://api.openai.com/v1/responses"), "gpt-6.3-astra", protocol: ProviderProtocol.OpenAiResponses);
        var persistentBody = new JsonObject();
        persistentConfig.ApplyGenerationControls(persistentBody, new(Enabled: true, Effort: DesktopThinkingOptions.PersistentEffort), true);
        Assert.False(persistentBody["store"]!.GetValue<bool>());
        Assert.Equal("24h", persistentBody["reasoning"]!["experimental"]!["persistent"]!["deadline"]!.GetValue<string>());
        Assert.Equal("reasoning.encrypted_content", persistentBody["include"]![0]!.GetValue<string>());
    }

    [Fact]
    public void DeepSeekAccountSupportsDeepSeekSearchAndThinking()
    {
        var config = new OpenAiChatConfiguration(new("https://api.deepseek.com/chat/completions"), "DeepSeek Account:deepseek-flash", apiModel: "deepseek-flash");
        Assert.True(config.SupportsDeepSeekSearch);
        var options = new JsonObject();
        config.ApplyGenerationControls(options, new(Enabled: true, Effort: "medium"), true);
        Assert.Equal("enabled", options["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal("high", options["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void OpenRouterUsesReasoningObjectShape()
    {
        var config = new OpenAiChatConfiguration(new("https://openrouter.ai/api/v1/chat/completions"), "anthropic/claude-opus-5-5");
        var on = new JsonObject();
        config.ApplyGenerationControls(on, new(Enabled: true, Effort: "high"), true);
        Assert.Equal("high", on["reasoning"]!["effort"]!.GetValue<string>());

        var offConfig = new OpenAiChatConfiguration(new("https://openrouter.ai/api/v1/chat/completions"), "custom/model");
        var off = new JsonObject();
        offConfig.ApplyGenerationControls(off, new(Enabled: false), true);
        Assert.False(off["reasoning"]!["enabled"]!.GetValue<bool>());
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
                await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"memory_list\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n", token);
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
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-fable-5-1")]
    [InlineData("claude-haiku-5-5")]
    public void DocumentedAdaptiveClaude55ModelsDoNotBecomeManualWhenGlobalBudgetIsEnabled(string model)
    {
        var configuration = new OpenAiChatConfiguration(new("http://127.0.0.1:1/messages"), model, protocol: ProviderProtocol.Anthropic);
        var options = new JsonObject();
        configuration.ApplyGenerationControls(options, new(Effort: "high", BudgetEnabled: true, BudgetTokens: 8192), true);
        Assert.Equal("adaptive", options["thinking"]!["type"]!.GetValue<string>());
        Assert.Null(options["thinking"]!["budget_tokens"]);
        Assert.Equal("high", options["output_config"]!["effort"]!.GetValue<string>());
    }

    [Fact]
    public void LegacyClaude35OmitsThinkingAndClaude45UsesDisabledShapeWhenOff()
    {
        var claude35 = new OpenAiChatConfiguration(new("http://127.0.0.1:1/messages"), "claude-3-5-sonnet-20241022", protocol: ProviderProtocol.Anthropic);
        var options35 = new JsonObject();
        claude35.ApplyGenerationControls(options35, new(Enabled: false), true);
        Assert.False(options35.ContainsKey("thinking"));
        Assert.False(options35.ContainsKey("output_config"));

        var claude45 = new OpenAiChatConfiguration(new("http://127.0.0.1:1/messages"), "claude-sonnet-4-5", protocol: ProviderProtocol.Anthropic);
        var options45 = new JsonObject();
        claude45.ApplyGenerationControls(options45, new(Enabled: false), true);
        Assert.Equal("disabled", options45["thinking"]!["type"]!.GetValue<string>());
        Assert.False(options45.ContainsKey("output_config"));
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
            ProviderProtocol.OpenAiResponses => OpenAiResponsesTests.AnswerResponse(),
            ProviderProtocol.Anthropic => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":0}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
            ProviderProtocol.Gemini => "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"answer\"}]},\"finishReason\":\"STOP\"}]}\n\n",
            ProviderProtocol.Ollama => "{\"message\":{\"role\":\"assistant\",\"content\":\"answer\"},\"done\":true,\"done_reason\":\"stop\"}\n",
            _ => "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
        };
        await LoopbackProviderServer.WriteAsync(stream, data, token);
    });
}
