using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    public bool SupportsDeepSeekSearch => Protocol == ProviderProtocol.OpenAiChat && ApiModel == "deepseek-flash" &&
        (Model.StartsWith("DeepSeek:", StringComparison.OrdinalIgnoreCase) || Endpoint.Host == "api.deepseek.com");

    internal void ApplyGenerationControls(JsonObject options, DesktopThinkingOptions settings, bool configured)
    {
        bool enabled = settings.Enabled && settings.Effort != "none";
        string effort = enabled ? settings.Effort : "none";
        string model = ApiModel.Trim().ToLowerInvariant();
        if (Protocol == ProviderProtocol.OpenAiResponses)
        {
            if (!options.ContainsKey("reasoning"))
            {
                options["reasoning"] = new JsonObject { ["effort"] = effort };
                if (enabled) options["reasoning"]!["summary"] = "auto";
            }
            if (options["service_tier"] is JsonValue selected && selected.TryGetValue<string>(out var selectedTier))
                options["service_tier"] = DesktopThinkingOptions.NormalizeTier(selectedTier);
            else if (settings.ServiceTierEnabled && !options.ContainsKey("service_tier"))
                options["service_tier"] = MappedServiceTier(settings.ServiceTier, model, Endpoint.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase));
            return;
        }
        options.Remove("service_tier");
        if (Protocol == ProviderProtocol.Anthropic)
        {
            ApplyAnthropicThinking(options, settings, configured, enabled, model);
            return;
        }
        if (Protocol == ProviderProtocol.Gemini)
        {
            var generation = options["generationConfig"] as JsonObject;
            if (generation?["thinkingConfig"] is not null) return;
            if (!configured && !model.StartsWith("gemini-", StringComparison.Ordinal)) return;
            generation ??= new JsonObject();
            options["generationConfig"] ??= generation;
            var thinking = new JsonObject { ["includeThoughts"] = enabled };
            if (!enabled) thinking["thinkingBudget"] = 0;
            else if (settings.BudgetEnabled) thinking["thinkingBudget"] = settings.BudgetTokens;
            else if (model.Contains("gemini-3", StringComparison.Ordinal))
                thinking["thinkingLevel"] = NearestEffort(effort, ["minimal", "low", "medium", "high"]).ToUpperInvariant();
            generation["thinkingConfig"] = thinking;
            return;
        }
        if (Protocol == ProviderProtocol.Ollama)
        {
            if (options.ContainsKey("think")) return;
            bool levels = model.Split('/')[^1].Split(':')[0] == "gpt-oss";
            if (levels && !enabled) throw new ArgumentException("Ollama GPT-OSS cannot disable thinking.");
            options["think"] = levels ? JsonValue.Create(NearestEffort(effort, ["low", "medium", "high"])) : JsonValue.Create(enabled);
            return;
        }
        if (options.ContainsKey("reasoning_effort") || options.ContainsKey("thinking") || options.ContainsKey("enable_thinking") || options.ContainsKey("thinking_budget")) return;
        if (SupportsDeepSeekSearch)
        {
            options["thinking"] = new JsonObject { ["type"] = enabled ? "enabled" : "disabled" };
            if (enabled) options["reasoning_effort"] = NearestEffort(effort, ["low", "high", "max"]);
            return;
        }
        string host = Endpoint.Host.ToLowerInvariant();
        bool qwen38 = model is "qwen3.8-max" or "qwen3.8-flash" or "qwen3.8-27b" or "qwen3.8-2.4t-a95b" ||
            model.StartsWith("qwen3.8-max-", StringComparison.Ordinal) || model.StartsWith("qwen3.8-flash-", StringComparison.Ordinal);
        bool dashscope = host is "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" or "dashscope-us.aliyuncs.com";
        if (qwen38)
        {
            if (enabled && settings.BudgetEnabled) options["thinking_budget"] = Math.Clamp(settings.BudgetTokens, 1, 32768);
            else options["reasoning_effort"] = enabled ? NearestEffort(effort, ["low", "medium", "xhigh"]) : "none";
        }
        else if (dashscope && (model.StartsWith("qwen", StringComparison.Ordinal) || model.StartsWith("qwq", StringComparison.Ordinal)))
        {
            bool always = model is "qwen3.7-max-preview" or "qwen3.7-max-2026-05-17" or "qwen3-next-80b-a3b-thinking" or
                "qwen3-235b-a22b-thinking-2507" or "qwen3-30b-a3b-thinking-2507" or "qwq-plus" || model.StartsWith("qwq-plus-", StringComparison.Ordinal);
            if (always && !enabled) throw new ArgumentException("This Qwen model cannot disable thinking.");
            options["enable_thinking"] = enabled;
            if (enabled && settings.BudgetEnabled) options["thinking_budget"] = Math.Clamp(settings.BudgetTokens, 1, 32768);
        }
        else if (host == "api.groq.com")
        {
            bool oss = model.StartsWith("openai/gpt-oss", StringComparison.Ordinal);
            if (oss && !enabled) throw new ArgumentException("Groq GPT-OSS cannot disable thinking.");
            if (oss || model == "qwen/qwen3.8-27b") options["reasoning_effort"] = enabled ? NearestEffort(effort, ["low", "medium", "high"]) : "none";
            else if (model == "qwen/qwen3.6-27b") options["reasoning_effort"] = enabled ? "default" : "none";
        }
        else if (host == "api.openai.com") options["reasoning_effort"] = effort;
        // An unrelated custom relay keeps its explicit protocol options; model names cannot select another vendor.
    }

    private static string NearestEffort(string effort, string[] accepted)
    {
        if (accepted.Contains(effort, StringComparer.Ordinal)) return effort;
        int wanted = Array.IndexOf(DesktopThinkingOptions.Efforts, effort);
        return accepted.MinBy(value => Math.Abs(Array.IndexOf(DesktopThinkingOptions.Efforts, value) - wanted) * 2 +
            (Array.IndexOf(DesktopThinkingOptions.Efforts, value) < wanted ? 1 : 0))!;
    }

    internal static string MappedServiceTier(string tier, string model, bool official)
    {
        tier = DesktopThinkingOptions.NormalizeTier(tier);
        if (!official || tier is "auto" or "default") return tier;
        string[] flex = ["gpt-6-astra", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna", "gpt-5.5", "gpt-5.5-pro", "gpt-5.4", "gpt-5.4-mini", "gpt-5.4-nano", "gpt-5.4-pro", "gpt-5.2", "gpt-5.1", "gpt-5", "gpt-5-mini", "gpt-5-nano", "o3", "o4-mini"];
        string[] fast = ["gpt-6-astra", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna", "gpt-5.5", "gpt-5.4", "gpt-5.4-mini", "gpt-5.2", "gpt-5.1", "gpt-5", "gpt-5-mini", "gpt-4.1", "gpt-4.1-mini", "gpt-4.1-nano", "gpt-4o", "gpt-4o-2024-05-13", "gpt-4o-mini", "o3", "o4-mini", "gpt-5.3-codex"];
        string[] standard = ["gpt-5.2-pro", "gpt-5-pro", "o1", "o1-pro", "o3-pro", "o3-mini", "gpt-4-turbo-2024-04-09", "gpt-4-0613", "gpt-3.5-turbo", "gpt-3.5-turbo-0125", "gpt-3.5-turbo-1106", "gpt-3.5-turbo-instruct", "davinci-002", "babbage-002"];
        if (!flex.Contains(model) && !fast.Contains(model) && !standard.Contains(model)) return tier;
        return tier switch { "flex" => flex.Contains(model) ? tier : "default", "fast" => fast.Contains(model) ? tier : "default",
            "ultrafast" => model == "gpt-5.6-sol" ? tier : fast.Contains(model) ? "fast" : "default", _ => tier };
    }
}
