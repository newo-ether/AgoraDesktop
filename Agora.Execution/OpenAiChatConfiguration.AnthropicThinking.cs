using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    private static void ApplyAnthropicThinking(JsonObject options, DesktopThinkingOptions settings, bool configured, bool enabled, string model)
    {
        if (options.ContainsKey("thinking")) return;
        bool noThinking = new[] { "claude-3-opus", "claude-3-sonnet", "claude-3-haiku", "claude-3-5-" }.Any(model.StartsWith);
        bool manual = !noThinking && !(model.Contains("4-6", StringComparison.Ordinal) || model.Contains("4.6", StringComparison.Ordinal)) &&
            new[] { "claude-3-7", "-4-0", "-4-1", "-4-5", "4.0", "4.1", "4.5", "-4-2025" }.Any(model.Contains);
        bool adaptive = model.Contains("4-6", StringComparison.Ordinal) || model.Contains("4.6", StringComparison.Ordinal) ||
            new[] { "sonnet-5", "opus-5", "fable-5", "mythos" }.Any(model.Contains);
        if (noThinking || !manual && !adaptive && !configured) return;
        string effort = NearestEffort(settings.Effort, ["low", "medium", "high", "xhigh", "max"]);
        if (!enabled && (model.Contains("fable", StringComparison.Ordinal) || model.Contains("mythos", StringComparison.Ordinal) ||
            model.Contains("opus-5", StringComparison.Ordinal) && effort is "xhigh" or "max"))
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
