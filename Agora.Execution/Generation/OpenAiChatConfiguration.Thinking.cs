using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    public bool SupportsDeepSeekSearch => Protocol == ProviderProtocol.OpenAiChat && ApiModel == "deepseek-flash" &&
        ThinkingFamily() == ThinkingProviderFamily.DeepSeek;

    internal void ApplyGenerationControls(JsonObject options, DesktopThinkingOptions settings, bool configured)
    {
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        var family = ThinkingFamily();
        var capability = ModelThinkingCapabilities.ForModel(family, ApiModel, ResponsesApi);
        var resolved = ThinkingResolution.Resolve(capability, requestedEnabled, settings.Effort,
            settings.BudgetEnabled, settings.BudgetTokens);
        string model = ApiModel.Trim().ToLowerInvariant();

        if (Protocol == ProviderProtocol.OpenAiResponses)
        {
            if (!options.ContainsKey("reasoning"))
            {
                bool persistent = resolved.Enabled && resolved.Effort == DesktopThinkingOptions.PersistentEffort;
                if (persistent)
                {
                    options["store"] = false;
                    AddResponsesInclude(options, "reasoning.encrypted_content");
                    options["reasoning"] = new JsonObject
                    {
                        ["summary"] = "auto",
                        ["experimental"] = new JsonObject
                        {
                            ["persistent"] = new JsonObject { ["deadline"] = "24h" }
                        }
                    };
                }
                else if (resolved.Enabled && (resolved.Effort is not null || resolved.BudgetTokens is not null))
                {
                    var reasoning = new JsonObject { ["summary"] = "auto" };
                    if (resolved.Effort is not null) reasoning["effort"] = resolved.Effort;
                    if (resolved.BudgetTokens is not null) reasoning["max_tokens"] = resolved.BudgetTokens.Value;
                    options["reasoning"] = reasoning;
                }
            }
            if (family == ThinkingProviderFamily.OpenAiCompatible && ModelThinkingCapabilities.IsQwen38ModelId(ApiModel))
            {
                if (!options.ContainsKey("chat_template_kwargs"))
                    options["chat_template_kwargs"] = BuildQwenTemplateKwargs(resolved);
                if (!options.ContainsKey("reasoning_effort"))
                {
                    string? eff = resolved.Disabled ? "none" : resolved.Effort;
                    if (eff is not null) options["reasoning_effort"] = eff;
                }
                if (resolved.BudgetTokens is { } budget && !options.ContainsKey("thinking_budget"))
                    options["thinking_budget"] = budget;
            }
            if (!capability.SupportsSamplingParams)
            {
                options.Remove("temperature");
                options.Remove("top_p");
            }
            if (options["service_tier"] is JsonValue selected && selected.TryGetValue<string>(out var selectedTier))
                options["service_tier"] = DesktopThinkingOptions.NormalizeTier(selectedTier);
            else if (settings.ServiceTierEnabled && !options.ContainsKey("service_tier"))
                options["service_tier"] = MappedServiceTier(settings.ServiceTier, model,
                    family == ThinkingProviderFamily.OpenAi);
            return;
        }

        options.Remove("service_tier");
        if (Protocol == ProviderProtocol.Anthropic)
        {
            ApplyAnthropicThinking(options, settings, resolved, configured, model);
            return;
        }

        if (Protocol == ProviderProtocol.Gemini)
        {
            var generation = options["generationConfig"] as JsonObject;
            if (generation?["thinkingConfig"] is not null) return;
            if (!configured && !model.StartsWith("gemini-", StringComparison.Ordinal)) return;
            generation ??= new JsonObject();
            options["generationConfig"] ??= generation;
            var thinking = new JsonObject { ["includeThoughts"] = resolved.Enabled };
            if (resolved.Disabled)
            {
                if (capability.SupportsThinkingBudget) thinking["thinkingBudget"] = 0;
            }
            else if (resolved.BudgetTokens is { } budget)
            {
                thinking["thinkingBudget"] = budget;
            }
            else if (resolved.Effort is { } effort)
            {
                thinking["thinkingLevel"] = effort.ToUpperInvariant();
            }
            generation["thinkingConfig"] = thinking;
            return;
        }

        if (Protocol == ProviderProtocol.Ollama)
        {
            if (options.ContainsKey("think")) return;
            options["think"] = resolved.Effort is not null
                ? JsonValue.Create(resolved.Effort)
                : JsonValue.Create(resolved.Enabled);
            return;
        }

        if (options.ContainsKey("reasoning_effort") || options.ContainsKey("thinking") ||
            options.ContainsKey("enable_thinking") || options.ContainsKey("thinking_budget") ||
            options.ContainsKey("reasoning"))
            return;

        if (!capability.SupportsSamplingParams)
        {
            options.Remove("temperature");
            options.Remove("top_p");
        }

        switch (family)
        {
            case ThinkingProviderFamily.DeepSeek:
                options["thinking"] = new JsonObject { ["type"] = resolved.Enabled ? "enabled" : "disabled" };
                if (resolved.Enabled && resolved.Effort is not null)
                    options["reasoning_effort"] = resolved.Effort;
                break;

            case ThinkingProviderFamily.Qwen:
                if (capability.SupportsEffort)
                {
                    string? eff = resolved.Disabled ? "none" : resolved.Effort;
                    if (eff is not null) options["reasoning_effort"] = eff;
                    if (resolved.BudgetTokens is { } budget) options["thinking_budget"] = budget;
                }
                else
                {
                    options["enable_thinking"] = resolved.Enabled;
                    if (resolved.BudgetTokens is { } budget) options["thinking_budget"] = budget;
                }
                break;

            case ThinkingProviderFamily.OpenRouter:
                if (resolved.Disabled)
                {
                    options["reasoning"] = new JsonObject { ["enabled"] = false };
                }
                else
                {
                    var reasoning = new JsonObject();
                    if (resolved.Effort is not null) reasoning["effort"] = resolved.Effort;
                    if (resolved.BudgetTokens is { } budget) reasoning["max_tokens"] = budget;
                    if (reasoning.Count > 0) options["reasoning"] = reasoning;
                }
                break;

            case ThinkingProviderFamily.Groq:
                if (!requestedEnabled && !capability.CanDisableThinking)
                {
                    if (resolved.Effort is not null) options["reasoning_effort"] = resolved.Effort;
                    options["include_reasoning"] = false;
                }
                else
                {
                    string? eff = resolved.Disabled
                        ? (capability.SupportsEffort ? "none" : null)
                        : resolved.Effort;
                    if (eff is not null) options["reasoning_effort"] = eff;
                }
                break;

            case ThinkingProviderFamily.OpenAi:
            {
                string? eff = resolved.Disabled
                    ? (capability.SupportsEffort ? "none" : null)
                    : resolved.Effort;
                if (eff is not null) options["reasoning_effort"] = eff;
                break;
            }

            default:
            {
                string? eff = resolved.Disabled
                    ? (capability.SupportsEffort ? "none" : null)
                    : resolved.Effort;
                if (eff is not null) options["reasoning_effort"] = eff;
                if (resolved.BudgetTokens is { } budget) options["thinking_budget"] = budget;
                if (ModelThinkingCapabilities.IsQwen38ModelId(ApiModel) && !options.ContainsKey("chat_template_kwargs"))
                    options["chat_template_kwargs"] = BuildQwenTemplateKwargs(resolved);
                break;
            }
        }
    }

    private static JsonObject BuildQwenTemplateKwargs(ResolvedThinking resolved)
    {
        var kwargs = new JsonObject { ["enable_thinking"] = resolved.Enabled };
        if (resolved.Enabled && resolved.Effort is not null)
            kwargs["reasoning_effort"] = resolved.Effort;
        return kwargs;
    }

    internal static void AddResponsesInclude(JsonObject options, string value)
    {
        var include = options["include"] as JsonArray ?? new JsonArray();
        if (!include.OfType<JsonValue>().Any(item => item.TryGetValue<string>(out var text) && text == value))
            include.Add(value);
        options["include"] = include;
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
