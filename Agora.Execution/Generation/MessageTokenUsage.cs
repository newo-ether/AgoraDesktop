using System.Text.Json;

namespace Agora.Execution;

// Mirrors Android TokenUsage.fromPersisted + tokenUsagePresentation (TokenUsagePresentation.kt):
// an all-zero or empty usage is absent, and a figure stays null when the provider never reported
// enough to derive it.
public sealed record MessageTokenUsage(long? Input, long? CachedInput, long? Output, double? TokensPerSecond)
{
    private static long? NonNegative(long value) => value >= 0 ? value : null;

    public static MessageTokenUsage? FromPayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        long? Count(string key) => payload.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;
        long? reportedInput = Count("inputTokenCount"), cached = Count("cachedInputTokenCount"),
            cacheWrite = Count("cacheWriteInputTokenCount"), uncached = Count("uncachedInputTokenCount"),
            reportedOutput = Count("outputTokenCount"), reasoning = Count("reasoningTokenCount");
        long total = Count("tokenCount") ?? 0;
        // TokenUsage.fromPersisted: an all-zero or empty usage is absent.
        if (total <= 0 && reportedInput is null && cached is null && cacheWrite is null &&
            uncached is null && reportedOutput is null && reasoning is null) return null;
        total = Math.Max(0L, total);
        reportedInput = reportedInput is { } inputValue ? NonNegative(inputValue) : null;
        cached = cached is { } cachedValue ? NonNegative(cachedValue) : null;
        uncached = uncached is { } uncachedValue ? NonNegative(uncachedValue) : null;
        reportedOutput = reportedOutput is { } outputValue ? NonNegative(outputValue) : null;
        long? input = reportedInput ?? (cached.HasValue && uncached.HasValue
            ? ProviderTokenUsage.AddCounts(cached.Value, uncached.Value)
            : reportedOutput is { } outputReport ? NonNegative(total - outputReport) : null);
        long? output = reportedOutput ?? (input is { } inputCount ? NonNegative(total - inputCount) : null);
        long? duration = Count("generationDurationMs");
        double? speed = duration is > 0 && output is > 0 ? output.Value * 1000.0 / duration.Value : null;
        return new MessageTokenUsage(input, cached, output, speed);
    }
}
