using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

// Projects one model's resolved controls into a fresh request body. Explicit endpoint options win.
internal static class GenerationControls
{
    internal static void Apply(JsonObject options, DesktopThinkingOptions settings, bool configured,
        ProviderProtocol protocol, string apiModel, ThinkingProviderFamily family)
    {
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        var capability = ModelThinkingCapabilities.ForModel(family, apiModel, protocol == ProviderProtocol.OpenAiResponses);
        var resolved = ThinkingResolution.Resolve(capability, requestedEnabled, settings.Effort,
            settings.BudgetEnabled, settings.BudgetTokens);
        string model = apiModel.Trim().ToLowerInvariant();

        bool localTemplate = family == ThinkingProviderFamily.OpenAiCompatible &&
            ModelThinkingCapabilities.UsesLocalEffortTemplate(apiModel);
        if (localTemplate && !options.ContainsKey("reasoning_effort") && !options.ContainsKey("reasoning") &&
            !options.ContainsKey("chat_template_kwargs") && !options.ContainsKey("enable_thinking") &&
            !options.ContainsKey("thinking") && !options.ContainsKey("thinking_budget"))
            options["chat_template_kwargs"] = new JsonObject { ["reasoning_effort"] = resolved.Disabled ? "off" : resolved.Effort };

        if (protocol == ProviderProtocol.OpenAiResponses)
        {
            ApplyResponses(options, settings, resolved, apiModel, family);
            return;
        }

        options.Remove("service_tier");
        if (protocol == ProviderProtocol.Anthropic)
        {
            ApplyAnthropicThinking(options, settings, resolved, configured, model, apiModel);
            return;
        }

        if (protocol == ProviderProtocol.Gemini)
        {
            ApplyGemini(options, resolved, configured, model);
            return;
        }

        if (protocol == ProviderProtocol.Ollama)
        {
            if (options.ContainsKey("think")) return;
            options["think"] = resolved.Effort is not null
                ? JsonValue.Create(resolved.Effort)
                : JsonValue.Create(resolved.Enabled);
            return;
        }

        ApplyChat(options, resolved, family, requestedEnabled, localTemplate, apiModel);
    }

    private static void ApplyChat(JsonObject options, ResolvedThinking resolved, ThinkingProviderFamily family,
        bool requestedEnabled, bool localTemplate, string apiModel)
    {
        var capability = resolved.Capability;
        if (localTemplate || options.ContainsKey("reasoning_effort") || options.ContainsKey("thinking") ||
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
                if (ModelThinkingCapabilities.IsQwen38ModelId(apiModel) && !options.ContainsKey("chat_template_kwargs"))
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

    private static void AddResponsesInclude(JsonObject options, string value)
    {
        var include = options["include"] as JsonArray ?? new JsonArray();
        if (!include.OfType<JsonValue>().Any(item => item.TryGetValue<string>(out var text) && text == value))
            include.Add(value);
        options["include"] = include;
    }

    private static void ApplyResponses(JsonObject options, DesktopThinkingOptions settings, ResolvedThinking resolved,
        string apiModel, ThinkingProviderFamily family)
    {
        var capability = resolved.Capability;
        string model = apiModel.Trim().ToLowerInvariant();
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
        if (family == ThinkingProviderFamily.OpenAiCompatible && ModelThinkingCapabilities.IsQwen38ModelId(apiModel))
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
            options["service_tier"] = OpenAiChatConfiguration.MappedServiceTier(settings.ServiceTier, model,
                family == ThinkingProviderFamily.OpenAi);
    }

    private static void ApplyGemini(JsonObject options, ResolvedThinking resolved, bool configured, string model)
    {
        var capability = resolved.Capability;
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
    }

    private static void ApplyAnthropicThinking(JsonObject options, DesktopThinkingOptions settings, ResolvedThinking resolved, bool configured, string model, string apiModel)
    {
        if (options.ContainsKey("thinking")) return;
        if (!configured && !model.StartsWith("claude", StringComparison.Ordinal)) return;
        var capability = resolved.Capability;
        bool hasThinkingControls = capability.SupportsEffort || capability.SupportsThinkingBudget;
        if (!hasThinkingControls)
        {
            if (!capability.SupportsSamplingParams)
            {
                options.Remove("temperature");
                options.Remove("top_p");
                options.Remove("top_k");
            }
            return;
        }

        if (resolved.Disabled)
        {
            options["thinking"] = new JsonObject { ["type"] = "disabled" };
        }
        else if (resolved.BudgetTokens is { } budget)
        {
            EnsureAnthropicMaxTokens(options, apiModel, budget);
            options["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget, ["display"] = "summarized" };
        }
        else if (capability.SupportsEffort)
        {
            options["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
        }
        else
        {
            int fallbackBudget = capability.ClampBudget(settings.BudgetTokens);
            EnsureAnthropicMaxTokens(options, apiModel, fallbackBudget);
            options["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = fallbackBudget, ["display"] = "summarized" };
        }

        if (!options.ContainsKey("output_config"))
        {
            string? outputEffort = resolved.Effort ?? capability.NearestEffort(settings.Effort);
            if (outputEffort is not null && (resolved.BudgetTokens is null || capability.SupportsEffortWithBudget))
                options["output_config"] = new JsonObject { ["effort"] = outputEffort };
        }

        bool thinkingActive = resolved.Enabled && options.ContainsKey("thinking");
        if (!capability.SupportsSamplingParams || thinkingActive)
        {
            options.Remove("temperature");
            options.Remove("top_k");
        }
        if (!capability.SupportsSamplingParams ||
            (thinkingActive && options["top_p"] is JsonValue top && top.TryGetValue<double>(out double topP) && topP < 0.95))
        {
            options.Remove("top_p");
        }
    }

    private static void EnsureAnthropicMaxTokens(JsonObject options, string apiModel, int budget)
    {
        int? maximum = options["max_tokens"]?.GetValue<int>();
        if (maximum is null)
        {
            int wanted = Math.Max(checked(budget + 4096), 16384);
            int? ceiling = ModelThinkingCapabilities.AnthropicMaxOutputTokens(apiModel);
            options["max_tokens"] = ceiling is { } cap ? Math.Min(wanted, cap) : wanted;
        }
        else if (maximum <= budget)
        {
            throw new ArgumentException("Anthropic output tokens must exceed the thinking budget.");
        }
    }
}
