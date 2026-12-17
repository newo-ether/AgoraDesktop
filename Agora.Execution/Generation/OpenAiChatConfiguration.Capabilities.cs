using Agora.Providers;

namespace Agora.Execution;

public sealed record ModelControls(bool Thinking, bool CanDisable, bool Budget, bool RequiredBudget,
    string[] Efforts, bool ServiceTier)
{
    internal static readonly ModelControls Unavailable = new(false, false, false, false, [], false);
}

public sealed partial class OpenAiChatConfiguration
{
    private static bool OllamaLevels(string model) => model.Split('/')[^1].Split(':')[0] == "gpt-oss";
    private static bool GroqLevels(string model) => model.StartsWith("openai/gpt-oss", StringComparison.Ordinal);

    private static (bool Qwen38, bool DashScopeQwen, bool Locked) QwenThinking(string host, string model)
    {
        bool qwen38 = model is "qwen3.8-max" or "qwen3.8-flash" or "qwen3.8-27b" or "qwen3.8-2.4t-a95b" ||
            model.StartsWith("qwen3.8-max-", StringComparison.Ordinal) || model.StartsWith("qwen3.8-flash-", StringComparison.Ordinal);
        bool dashscope = host is "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" or "dashscope-us.aliyuncs.com";
        bool always = model is "qwen3.7-max-preview" or "qwen3.7-max-2026-05-17" or "qwen3-next-80b-a3b-thinking" or
                "qwen3-235b-a22b-thinking-2507" or "qwen3-30b-a3b-thinking-2507" or "qwq-plus" || model.StartsWith("qwq-plus-", StringComparison.Ordinal);
        return (qwen38, dashscope && (model.StartsWith("qwen", StringComparison.Ordinal) ||
            model.StartsWith("qwq", StringComparison.Ordinal)), always);
    }

    private static (bool Unsupported, bool Manual, bool Adaptive) AnthropicThinking(string model)
    {
        bool noThinking = new[] { "claude-3-opus", "claude-3-sonnet", "claude-3-haiku", "claude-3-5-" }.Any(model.StartsWith);
        bool manual = !noThinking && !(model.Contains("4-6", StringComparison.Ordinal) || model.Contains("4.6", StringComparison.Ordinal)) &&
            new[] { "claude-3-7", "-4-0", "-4-1", "-4-5", "4.0", "4.1", "4.5", "-4-2025" }.Any(model.Contains);
        bool adaptive = model.Contains("4-6", StringComparison.Ordinal) || model.Contains("4.6", StringComparison.Ordinal) ||
            new[] { "sonnet-5", "opus-5", "fable-5", "mythos" }.Any(model.Contains);
        return (noThinking, manual, adaptive);
    }

    private static bool AnthropicLocked(string model, string effort) =>
        (model.Contains("fable", StringComparison.Ordinal) || model.Contains("mythos", StringComparison.Ordinal) ||
            model.Contains("opus-5", StringComparison.Ordinal) && effort is "xhigh" or "max");

    // Read the same protocol and model policy as ApplyGenerationControls. A caller's
    // explicit endpoint options take precedence over conversational overrides.
    public ModelControls ControlsFor(DesktopThinkingOptions settings)
    {
        string model = ApiModel.Trim().ToLowerInvariant();
        string host = Endpoint.Host.ToLowerInvariant();
        var options = Options.Element;
        bool Has(string key) => options.TryGetProperty(key, out _);
        var off = ModelControls.Unavailable;
        ModelControls Allowed(string[] efforts, bool budget = false, bool locked = false, bool required = false) =>
            new(true, !locked, budget, required, efforts, false);

        switch (Protocol)
        {
            case ProviderProtocol.OpenAiResponses:
                return (Has("reasoning") ? off : Allowed(DesktopThinkingOptions.Efforts)) with { ServiceTier = !Has("service_tier") };
            case ProviderProtocol.Anthropic:
                var (unsupported, manual, adaptive) = AnthropicThinking(model);
                if (unsupported || Has("thinking")) return off;
                if (manual) return Allowed([], budget: true, required: true);
                return Allowed(Has("output_config") ? [] : ["low", "medium", "high", "xhigh", "max"],
                    !adaptive, AnthropicLocked(model, settings.Effort));
            case ProviderProtocol.Gemini:
                if (options.TryGetProperty("generationConfig", out var generation) &&
                    generation.ValueKind == System.Text.Json.JsonValueKind.Object && generation.TryGetProperty("thinkingConfig", out _)) return off;
                return Allowed(model.Contains("gemini-3", StringComparison.Ordinal) ? ["minimal", "low", "medium", "high"] : [], budget: true);
            case ProviderProtocol.Ollama:
                if (Has("think")) return off;
                return OllamaLevels(model) ? Allowed(["low", "medium", "high"], locked: true) : Allowed([]);
        }
        if (Has("reasoning_effort") || Has("thinking") || Has("enable_thinking") || Has("thinking_budget")) return off;
        if (SupportsDeepSeekSearch) return Allowed(["low", "high", "max"]);
        var (qwen38, dashscope, always) = QwenThinking(host, model);
        if (qwen38) return Allowed(["low", "medium", "xhigh"], budget: true);
        if (dashscope) return Allowed([], budget: true, locked: always);
        if (host == "api.groq.com")
        {
            if (GroqLevels(model)) return Allowed(["low", "medium", "high"], locked: true);
            if (model == "qwen/qwen3.8-27b") return Allowed(["low", "medium", "high"]);
            if (model == "qwen/qwen3.6-27b") return Allowed([]);
        }
        return host == "api.openai.com" ? Allowed(DesktopThinkingOptions.Efforts) : off;
    }

    public DesktopThinkingOptions DisplayThinking(DesktopThinkingOptions settings)
    {
        var controls = ControlsFor(settings);
        return settings with
        {
            Enabled = controls.Thinking && settings.Enabled && settings.Effort != "none",
            Effort = controls.Efforts.Length > 0 ? NearestEffort(settings.Effort, controls.Efforts) : settings.Effort,
            BudgetEnabled = controls.Budget && (controls.RequiredBudget || settings.BudgetEnabled),
            ServiceTierEnabled = controls.ServiceTier && settings.ServiceTierEnabled
        };
    }
}
