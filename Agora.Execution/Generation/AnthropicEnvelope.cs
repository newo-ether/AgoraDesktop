using System.Text.RegularExpressions;

namespace Agora.Execution;

// Android provider/cloud api/util/tokens AnthropicModelId + FamilyEnvelopeCosts +
// ContextCostModels.familyOfModelName. Anthropic charges a documented tool-use system prompt
// once per request that carries tools; no other family publishes such a cost, so every other
// model keeps the shared zero preamble.
internal static class AnthropicEnvelope
{
    private enum Tier { Opus, Sonnet, Haiku }

    // Android AnthropicModelId: "4-5" or "4.5" style version, never part of a longer number.
    private static readonly Regex VersionPair = new(@"(?<!\d)(\d{1,2})[-.](\d{1,2})(?!\d)",
        RegexOptions.CultureInvariant);
    private static readonly Regex MajorOnly = new(@"(?<![\d.])(\d{1,2})(?![\d.])", RegexOptions.CultureInvariant);

    // Key is the version scaled by ten, so 4.5 is 45 and 5 is 50. Values come from the
    // Anthropic tool-use overview, `auto, none` column, which is the tool choice Agora sends.
    private static readonly Dictionary<(Tier, int), int> ToolUseSystemPrompt = new()
    {
        [(Tier.Opus, 55)] = 286,
        [(Tier.Opus, 50)] = 286,
        [(Tier.Opus, 48)] = 290,
        [(Tier.Opus, 47)] = 675,
        [(Tier.Opus, 46)] = 497,
        [(Tier.Opus, 45)] = 496,
        [(Tier.Opus, 41)] = 313,
        [(Tier.Opus, 40)] = 313,
        [(Tier.Sonnet, 50)] = 354,
        [(Tier.Sonnet, 46)] = 497,
        [(Tier.Sonnet, 45)] = 496,
        [(Tier.Sonnet, 40)] = 313,
        [(Tier.Haiku, 45)] = 496,
        [(Tier.Haiku, 35)] = 264
    };

    // An unrecognised id takes the largest published value, because over-estimating the
    // window is the safe direction.
    private static readonly int LargestPublished = ToolUseSystemPrompt.Values.Max();

    /// <summary>Margin-adjusted preamble a request pays once when it carries any tool.</summary>
    internal static int ToolSetOverheadTokens(string? modelName) =>
        string.IsNullOrEmpty(modelName) || !IsAnthropic(modelName) ? 0 : SafetyMargin(ToolUseOverhead(modelName));

    // Android ContextCostModels.familyOfModelName: a bare claude name or an anthropic/
    // namespace component is the only way a model id establishes the Anthropic family.
    private static bool IsAnthropic(string modelName)
    {
        string[] components = modelName.Trim().ToLowerInvariant().Split('/');
        string name = components[^1].Trim();
        if (name.StartsWith("claude", StringComparison.Ordinal)) return true;
        for (int index = 0; index < components.Length - 1; index++)
            if (components[index] == "anthropic") return true;
        return false;
    }

    private static int ToolUseOverhead(string modelName)
    {
        string name = modelName[(modelName.LastIndexOf('/') + 1)..].ToLowerInvariant();
        Tier? tier = name.Contains("opus", StringComparison.Ordinal) ? Tier.Opus
            : name.Contains("sonnet", StringComparison.Ordinal) ? Tier.Sonnet
            : name.Contains("haiku", StringComparison.Ordinal) ? Tier.Haiku
            : null;
        int major, minor;
        var pair = VersionPair.Match(name);
        if (pair.Success)
        {
            major = int.Parse(pair.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            minor = int.Parse(pair.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            var single = MajorOnly.Match(name);
            if (!single.Success) return LargestPublished;
            major = int.Parse(single.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            minor = 0;
        }
        if (tier is null) return LargestPublished;
        return ToolUseSystemPrompt.GetValueOrDefault((tier.Value, major * 10 + minor), LargestPublished);
    }

    // Android SafetyMargin.Default: eleven tenths, rounded up.
    private static int SafetyMargin(int raw) => checked((int)((raw * 11L + 9) / 10));
}
