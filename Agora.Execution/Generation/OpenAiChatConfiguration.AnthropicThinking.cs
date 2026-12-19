using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    private void ApplyAnthropicThinking(JsonObject options, DesktopThinkingOptions settings, ResolvedThinking resolved, bool configured, string model)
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
            EnsureAnthropicMaxTokens(options, budget);
            options["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget, ["display"] = "summarized" };
        }
        else if (capability.SupportsEffort)
        {
            options["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
        }
        else
        {
            int fallbackBudget = capability.ClampBudget(settings.BudgetTokens);
            EnsureAnthropicMaxTokens(options, fallbackBudget);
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

    private void EnsureAnthropicMaxTokens(JsonObject options, int budget)
    {
        int? maximum = options["max_tokens"]?.GetValue<int>();
        if (maximum is null)
        {
            int wanted = Math.Max(checked(budget + 4096), 16384);
            int? ceiling = ModelThinkingCapabilities.AnthropicMaxOutputTokens(ApiModel);
            options["max_tokens"] = ceiling is { } cap ? Math.Min(wanted, cap) : wanted;
        }
        else if (maximum <= budget)
        {
            throw new ArgumentException("Anthropic output tokens must exceed the thinking budget.");
        }
    }
}
