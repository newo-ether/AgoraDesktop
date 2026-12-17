using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    private static void ApplyAnthropicThinking(JsonObject options, DesktopThinkingOptions settings, bool configured, bool enabled, string model)
    {
        if (options.ContainsKey("thinking")) return;
        var (noThinking, manual, adaptive) = AnthropicThinking(model);
        if (noThinking || !manual && !adaptive && !configured) return;
        string effort = NearestEffort(settings.Effort, ["low", "medium", "high", "xhigh", "max"]);
        if (!enabled && AnthropicLocked(model, effort))
            throw new ArgumentException("The selected Anthropic model and effort cannot disable thinking.");
        if (!manual && !options.ContainsKey("output_config")) options["output_config"] = new JsonObject { ["effort"] = effort };
        if (!enabled)
        {
            if (!manual) options["thinking"] = new JsonObject { ["type"] = "disabled" };
            return;
        }
        if (manual || !adaptive && settings.BudgetEnabled)
        {
            int budget = Math.Max(1024, settings.BudgetTokens);
            int? maximum = options["max_tokens"]?.GetValue<int>();
            if (maximum is null) options["max_tokens"] = checked(budget + 4096);
            else if (maximum <= budget) throw new ArgumentException("Anthropic output tokens must exceed the thinking budget.");
            options["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget, ["display"] = "summarized" };
            options.Remove("output_config");
            options.Remove("temperature");
            if (options["top_p"] is JsonValue top && top.GetValue<double>() < .95) options.Remove("top_p");
        }
        else options["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
        if (adaptive && !model.Contains("4-6", StringComparison.Ordinal) && !model.Contains("4.6", StringComparison.Ordinal))
        {
            options.Remove("temperature"); options.Remove("top_p"); options.Remove("top_k");
        }
    }
}
