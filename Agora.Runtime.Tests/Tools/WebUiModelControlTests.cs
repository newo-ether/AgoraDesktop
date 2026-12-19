using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiModelControlTests
{
    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat, "api.openai.com", "gpt-test", true, false, true, false)]
    [InlineData(ProviderProtocol.OpenAiResponses, "api.openai.com", "gpt-test", true, false, true, true)]
    [InlineData(ProviderProtocol.OpenAiChat, "api.groq.com", "openai/gpt-oss-120b", true, false, false, false)]
    [InlineData(ProviderProtocol.Gemini, "example.invalid", "gemini-3", true, true, true, false)]
    [InlineData(ProviderProtocol.OpenAiChat, "dashscope.aliyuncs.com", "qwq-plus", true, true, false, false)]
    [InlineData(ProviderProtocol.Anthropic, "example.invalid", "claude-3-5-sonnet", false, false, false, false)]
    [InlineData(ProviderProtocol.Anthropic, "example.invalid", "claude-sonnet-4-5", true, true, true, false)]
    [InlineData(ProviderProtocol.Anthropic, "example.invalid", "claude-opus-5-5", true, false, false, false)]
    [InlineData(ProviderProtocol.Anthropic, "example.invalid", "claude-opus-5", true, true, true, false)]
    [InlineData(ProviderProtocol.OpenAiChat, "example.invalid", "qwq-plus", true, true, true, false)]
    [InlineData(ProviderProtocol.OpenAiChat, "example.invalid", "qwen3.8-27b", true, true, true, false)]
    public void ProjectedCapabilitiesMatchCompiledRequests(ProviderProtocol protocol, string host, string model,
        bool thinking, bool budget, bool canDisable, bool tier)
    {
        var config = new OpenAiChatConfiguration(new Uri("https://" + host + "/v1"), model, protocol: protocol);
        var options = new DesktopThinkingOptions(Effort: "xhigh", BudgetEnabled: true, ServiceTierEnabled: true);
        var policy = config.ControlsFor(options);
        var displayed = config.DisplayThinking(options);
        Assert.Equal(thinking, policy.Thinking);
        Assert.Equal(budget, displayed.BudgetEnabled);
        Assert.Equal(canDisable, policy.CanDisable);
        Assert.Equal(tier, displayed.ServiceTierEnabled);
        var payload = new JsonObject();
        config.ApplyGenerationControls(payload, options, true);
        Assert.Equal(tier, payload.ContainsKey("service_tier"));
        Assert.Equal(budget, payload.ContainsKey("thinking_budget") || payload["thinking"]?["budget_tokens"] != null ||
            payload["generationConfig"]?["thinkingConfig"]?["thinkingBudget"] != null);
        // Never reject locally when thinking cannot be disabled; resolve to lowest valid setting instead.
        var offPayload = new JsonObject();
        config.ApplyGenerationControls(offPayload, options with { Enabled = false }, true);
        if (thinking && !canDisable && protocol == ProviderProtocol.OpenAiChat && host == "api.groq.com")
            Assert.False(offPayload["include_reasoning"]!.GetValue<bool>());
    }
}
