using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopModelNamesTests
{
    // Android CustomProviderIdentityPolicyTest cases, including unknown variants and invalid dates.
    [Theory]
    [InlineData("amazon/nova-2-lite-v1", "Nova 2 Lite")]
    [InlineData("anthropic/claude-fable-5:batch", "Claude Fable 5")]
    [InlineData("anthropic/claude-opus-5-fast", "Claude Opus 5")]
    [InlineData("google/gemini-3-flash-preview", "Gemini 3 Flash")]
    [InlineData("gemini-2.5-pro-preview", "Gemini 2.5 Pro")]
    [InlineData("gemini-3-flash-PREVIEW", "Gemini 3 Flash")]
    [InlineData("deepseek/deepseek-v4-flash-0731", "DeepSeek V4 Flash 0731")]
    [InlineData("deepseek/deepseek-v4-flash-0831", "DeepSeek V4 Flash 0831")]
    [InlineData("claude-sonnet-4-5-20250929", "Claude Sonnet 4.5")]
    [InlineData("anthropic/claude-3-5-sonnet-20241022", "Claude 3.5 Sonnet")]
    [InlineData("deepseek/deepseek-r1-0528", "DeepSeek R1 0528")]
    [InlineData("openai/gpt-4o-mini", "GPT 4o Mini")]
    [InlineData("qwen/qwen3.5-27b-vl", "Qwen 3.5 27B VL")]
    [InlineData("openbmb/minicpm5-15b-a2.5b", "MiniCPM5 15B A2.5B")]
    [InlineData("qwen/qwen3.8:free", "Qwen 3.8")]
    [InlineData("qwen/qwen3.8:FREE", "Qwen 3.8")]
    [InlineData("anthropic/claude-opus-5:free", "Claude Opus 5")]
    [InlineData("zai/glm-4.5-air", "GLM 4.5 Air")]
    [InlineData("xiaomi/mimo-v2-flash", "MiMo V2 Flash")]
    [InlineData("minimax/minimax-m2.1", "MiniMax M2.1")]
    [InlineData("vendor/model-a3b-e4b-a70b-oss-tts", "Model A3B E4B A70B OSS TTS")]
    [InlineData("vendor/GLM-MIMO-MINIMAX-A3B-E4B-A70B-OSS-TTS", "GLM MiMo MiniMax A3B E4B A70B OSS TTS")]
    [InlineData("vendor/vision-2-fast", "Vision 2 Fast")]
    [InlineData("vendor/model-0731", "Model 0731")]
    [InlineData("vendor/model-20250929", "Model 20250929")]
    [InlineData("vendor/bar-v1", "Bar V1")]
    [InlineData("claude-fast-5", "Claude Fast 5")]
    [InlineData("claude-opus-5-thinking", "Claude Opus 5 Thinking")]
    [InlineData("claude-opus-5:thinking", "Claude Opus 5:thinking")]
    [InlineData("claude-opus-5-20251340", "Claude Opus 5 20251340")]
    [InlineData("deepseek-v4-flash-1332", "DeepSeek V4 Flash 1332")]
    [InlineData("vendor/model-preview", "Model Preview")]
    [InlineData("gemini-2.5-pro-preview-03-25", "Gemini 2.5 Pro Preview 03 25")]
    [InlineData("gemini--preview", "Gemini Preview")]
    [InlineData("vendor/glmtoken-mimosa-loss-a8b-tts2", "Glmtoken Mimosa Loss A8b Tts2")]
    [InlineData("Claude Opus 5", "Claude Opus 5")]
    [InlineData("Gemini 3 Flash", "Gemini 3 Flash")]
    [InlineData("GLM 4.5 Air", "GLM 4.5 Air")]
    [InlineData("MiMo V2 Flash", "MiMo V2 Flash")]
    [InlineData("MiniMax M2.1", "MiniMax M2.1")]
    [InlineData("Model A3B E4B A70B OSS TTS", "Model A3B E4B A70B OSS TTS")]
    [InlineData("Qwen 3.8", "Qwen 3.8")]
    [InlineData("  qwen__3.5--vl  ", "Qwen 3.5 VL")]
    [InlineData("MiniCPM5 15B A2.5B", "MiniCPM5 15B A2.5B")]
    [InlineData("   ", "")]
    [InlineData("vendor/trailing/", "Vendor/trailing/")]
    [InlineData("nova-2.5-pro-v1:0", "Nova 2.5 Pro")]
    [InlineData("claude-4-5-sonnet-20240229-fast", "Claude 4.5 Sonnet")]
    [InlineData("claude-4-5-sonnet-20250229", "Claude 4 5 Sonnet 20250229")]
    public void InferenceMatchesAndroid(string model, string expected) =>
        Assert.Equal(expected, DesktopModelNames.Infer(model));

    [Fact]
    public async Task ExplicitNamesOverrideInferenceButBothRemainSearchableAndRequestsKeepTheirIds()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: new MemoryProviderKeyVault());
        var model = new DesktopModelReference("Relay", "anthropic/claude-sonnet-4-5-20250929:batch");
        runtime.SaveProvider(new(model.Provider, ProviderProtocol.OpenAiChat, "https://example.invalid/v1", false, []));
        runtime.SaveCustomModel(null, model);
        var state = runtime.ReadChatModels(null);
        Assert.Equal("Claude Sonnet 4.5 (Relay)", state.Selected?.Label);
        Assert.Equal(model.Model, state.Configuration?.ApiModel);
        Assert.Equal(model.Prefixed, state.Configuration?.Model);
        Assert.Empty(runtime.ReadModelAliases());

        runtime.SetModelAlias(model, "Preferred", false);
        var names = runtime.ReadModelNames();
        Assert.Equal("Preferred", names.Label(model.Prefixed));
        Assert.Equal("Preferred", runtime.ReadChatModels(null).Selected?.Label);
        foreach (var query in new[] { "PREFERRED", "sonnet 4.5", "relay", "20250929:batch" })
            Assert.True(names.Matches(model, query));
        Assert.False(names.Matches(model, "another model"));
        runtime.SetModelAlias(model, "  ");
        Assert.Equal("Claude Sonnet 4.5", runtime.ReadChatModels(null).Selected?.Label);
        Assert.Equal(model.Model, runtime.ReadChatModels(null).Configuration?.ApiModel);
    }

    [Fact]
    public async Task BuiltInNamesAreHiddenInBothSelectorsUnlessExplicitlyRequested()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var model = new DesktopModelReference("OpenAI", "gpt-6.3-astra");
        runtime.SetProviderKey(model.Provider, "fixture");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        foreach (bool? show in new bool?[] { null, true, false })
        {
            runtime.SetModelAlias(model, "GPT 6.3 Astra", show);
            var expected = show == true ? "GPT 6.3 Astra (OpenAI)" : "GPT 6.3 Astra";
            Assert.Equal(expected, runtime.ReadModelNames().Label(model));
            Assert.Equal(expected, runtime.ReadChatModels(model.Prefixed, true).Selected?.Label);
            Assert.Equal(expected, runtime.ReadChatModels(model.Prefixed).Selected?.Label);
        }
    }

    [Fact]
    public void ProviderLabelsFollowLanguageWithoutChangingIdentityOrUserNames()
    {
        const string key = "ChatGPT Account";
        Assert.Equal(key, ChatGptAccount.ProviderDisplayName);
        var model = new DesktopModelReference(key, "gpt-test");
        var provider = new DesktopProviderInfo(key, ProviderProtocol.OpenAiChat, "", true, []);
        var settings = new JsonObject
        {
            ["modelAliases"] = new JsonObject { [model.Prefixed] = key },
            ["modelProviderNames"] = new JsonObject { [model.Prefixed] = true }
        };
        foreach (var (language, expected) in new[] { ("en", key), ("zh", "ChatGPT 账号"),
            ("zh-Hant", "ChatGPT 帳號"), ("de", "ChatGPT-Konto"), ("es", "Cuenta de ChatGPT"), ("en", key) })
        {
            settings["appLanguage"] = language;
            var names = new DesktopModelNames(settings, [provider]);
            Assert.Equal(expected, names.ProviderName(key));
            Assert.True(names.Matches(model, expected));
            Assert.Equal($"ChatGPT Account ({expected})", names.Label(model.Prefixed));
            Assert.Equal(key, names.RawAlias(model));
            Assert.Equal(names.Label(model), new DesktopModelNames(settings, []).Label(model.Prefixed));
            Assert.Equal(key, new DesktopModelNames(settings, [provider with { BuiltIn = false }]).ProviderName(key));
        }
        Assert.Equal("ChatGPT Account:gpt-test", model.Prefixed);
        Assert.Equal("DeepSeek · 登录失败 (HTTP 400)", AccountPresentation.Error("zh", "DeepSeek sign-in failed (HTTP 400)"));
        Assert.Equal("登录超时", AccountPresentation.Page("zh", "Sign-in timed out").Message);
        Assert.Equal("Settings", AccountPresentation.Error("zh", "Settings"));
    }

    [Fact]
    public void ProviderIdsAreResolvedForDisplayOnly()
    {
        const string id = "custom-provider-23c4f231-5ea4-47c7-b09d-621c2a3c6420";
        var model = new DesktopModelReference(id, "models/gemini-3-flash-preview");
        var settings = new JsonObject
        {
            ["customProviders"] = new JsonArray(new JsonObject { ["id"] = id, ["name"] = "Relay X" }),
            ["modelAliases"] = new JsonObject { [model.Prefixed] = "Fast via " + id }
        };
        var names = new DesktopModelNames(settings, []);
        Assert.Equal("gemini-3-flash-preview", names.ApiName(model.Model));
        Assert.Equal("Fast via Relay X (Relay X)", names.Label(model));
        Assert.Equal("Fast via " + id, names.RawAlias(model));
        settings.Remove("customProviders");
        Assert.Equal("Fast via Custom (Custom)", new DesktopModelNames(settings, []).Label(model));
        settings["modelAliases"]![model.Prefixed] = "  ";
        Assert.Equal("Gemini 3 Flash", new DesktopModelNames(settings, []).Alias(model));
    }
}
