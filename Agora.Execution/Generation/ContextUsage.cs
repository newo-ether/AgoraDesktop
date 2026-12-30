using System.Globalization;

namespace Agora.Execution;

public sealed record ContextPart(string Key, int Tokens)
{
    public string Label => ContextUsage.CompactLabel(Tokens);
}

public sealed record ContextUsage(int TokenBudget, int SystemTokens, int ToolTokens, int MessageTokens,
    int CompactThresholdPercent, bool CompactEnabled)
{
    public IReadOnlyList<ContextImageEstimate> ImageEstimates { get; init; } = [];
    public bool HasHeuristicImages => ImageEstimates.Any(image => image.Basis == ImageEstimateBasis.Heuristic);
    public bool HasMissingImageDimensions => ImageEstimates.Any(image => image.Basis == ImageEstimateBasis.MissingDimensions);
    public bool HasUnavailableImages => ImageEstimates.Any(image => image.Unavailable);
    // Consecutive estimates are value snapshots. Rebuilding the same image details
    // on another projection must not invalidate otherwise identical context usage.
    public bool Equals(ContextUsage? other) => ReferenceEquals(this, other) || other is not null &&
        TokenBudget == other.TokenBudget && SystemTokens == other.SystemTokens && ToolTokens == other.ToolTokens &&
        MessageTokens == other.MessageTokens && CompactThresholdPercent == other.CompactThresholdPercent &&
        CompactEnabled == other.CompactEnabled && ImageEstimates.SequenceEqual(other.ImageEstimates);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HashCode.Combine(TokenBudget, SystemTokens, ToolTokens, MessageTokens, CompactThresholdPercent, CompactEnabled));
        foreach (var image in ImageEstimates) hash.Add(image);
        return hash.ToHashCode();
    }

    public long EstimatedTokens => (long)SystemTokens + ToolTokens + MessageTokens;
    public bool OverCompactThreshold => EstimatedTokens >= ((long)TokenBudget * CompactThresholdPercent + 99) / 100;
    public double Fraction => Math.Clamp((double)EstimatedTokens / TokenBudget, 0, 1);
    public string UsageLabel => "~" + CompactLabel(EstimatedTokens) + " / " + CompactLabel(TokenBudget) + " tokens";
    public string PercentLabel => Math.Floor((double)EstimatedTokens * 100 / TokenBudget + .5).ToString(CultureInfo.InvariantCulture) + "%";
    public IReadOnlyList<ContextPart> Parts
    {
        get
        {
            int reserved = CompactEnabled ? TokenBudget - (int)(((long)TokenBudget * CompactThresholdPercent + 99) / 100) : 0;
            var parts = new List<ContextPart> { new("system", SystemTokens), new("tools", ToolTokens), new("messages", MessageTokens),
                new("free", (int)Math.Max(0, TokenBudget - Math.Min(TokenBudget, EstimatedTokens) - reserved)) };
            if (CompactEnabled) parts.Add(new("reserved", reserved));
            return parts.AsReadOnly();
        }
    }

    public static string CompactLabel(long tokens)
    {
        tokens = Math.Max(0, tokens);
        long unit = tokens >= 1048576 ? 1048576 : tokens > 1000 ? 1024 : 1;
        if (unit == 1) return tokens.ToString(CultureInfo.InvariantCulture);
        long tenths = (tokens * 10 + unit / 2) / unit;
        return (tenths / 10).ToString(CultureInfo.InvariantCulture) + (tenths % 10 == 0 ? "" : "." + tenths % 10) + (unit == 1024 ? "K" : "M");
    }
}
