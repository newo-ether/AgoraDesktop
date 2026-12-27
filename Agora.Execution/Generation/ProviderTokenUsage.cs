using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Mirrors Android TokenUsage: optional categories stay null when the provider did not report
// enough information, so an unknown cache split never reads as a real zero.
public sealed record ProviderTokenUsage(
    long TotalTokenCount,
    long? InputTokenCount = null,
    long? CachedInputTokenCount = null,
    long? CacheWriteInputTokenCount = null,
    long? UncachedInputTokenCount = null,
    long? OutputTokenCount = null,
    long? ReasoningTokenCount = null,
    long? GenerationDurationMs = null)
{
    /// <summary>Only provider-reported per-message counters, never the raw provider payload.</summary>
    public static ProviderTokenUsage? FromPersisted(JsonElement payload)
    {
        long? Count(string key) => payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long count) && count >= 0 ? count : null;
        var usage = new ProviderTokenUsage(Count("tokenCount") ?? 0, Count("inputTokenCount"),
            Count("cachedInputTokenCount"), Count("cacheWriteInputTokenCount"), Count("uncachedInputTokenCount"),
            Count("outputTokenCount"), Count("reasoningTokenCount"), Count("generationDurationMs"));
        return usage.TotalTokenCount > 0 || usage.InputTokenCount.HasValue || usage.CachedInputTokenCount.HasValue ||
            usage.CacheWriteInputTokenCount.HasValue || usage.UncachedInputTokenCount.HasValue ||
            usage.OutputTokenCount.HasValue || usage.ReasoningTokenCount.HasValue ? usage : null;
    }

    public ProviderTokenUsage PlusRequest(ProviderTokenUsage other) => new(
        AddCounts(TotalTokenCount, other.TotalTokenCount),
        AddReported(InputTokenCount, other.InputTokenCount),
        AddReported(CachedInputTokenCount, other.CachedInputTokenCount),
        AddReported(CacheWriteInputTokenCount, other.CacheWriteInputTokenCount),
        AddReported(UncachedInputTokenCount, other.UncachedInputTokenCount),
        AddReported(OutputTokenCount, other.OutputTokenCount),
        AddReported(ReasoningTokenCount, other.ReasoningTokenCount),
        GenerationDurationMs is { } first && other.GenerationDurationMs is { } second && first <= long.MaxValue - second
            ? first + second : null);

    public static long AddCounts(long first, long second) =>
        first >= long.MaxValue - second ? long.MaxValue : first + second;

    private static long? AddReported(long? first, long? second) =>
        first.HasValue && second.HasValue ? AddCounts(first.Value, second.Value) : null;

    /// <summary>
    /// Mirrors OpenAiUsage.toTokenUsage from the Android cloud provider. Desktop providers
    /// normalize every protocol into this OpenAI usage shape before it reaches the worker.
    /// </summary>
    public static ProviderTokenUsage FromOpenAiUsage(JsonElement usage)
    {
        static JsonElement Nested(JsonElement source, string name) =>
            source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Object ? field : default;
        static long? Count(JsonElement source, string name) =>
            source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out long number) ? Math.Max(0L, number) : null;
        JsonElement promptDetails = Nested(usage, "prompt_tokens_details");
        JsonElement completionDetails = Nested(usage, "completion_tokens_details");
        long? input = Count(usage, "prompt_tokens");
        long? cached = Count(usage, "prompt_cache_hit_tokens") ?? Count(promptDetails, "cached_tokens");
        long? miss = Count(usage, "prompt_cache_miss_tokens");
        long? uncached = miss ?? (input.HasValue && cached.HasValue ? Math.Max(0L, input.Value - cached.Value) : null);
        long? output = Count(usage, "completion_tokens");
        long? reasoning = Count(completionDetails, "reasoning_tokens");
        long total = Count(usage, "total_tokens") ?? AddCounts(input ?? 0L, output ?? 0L);
        long? derivedInput = input ?? (cached.HasValue && uncached.HasValue ? AddCounts(cached.Value, uncached.Value) : null);
        long? cacheWrite = Count(usage, "cache_write_tokens") ?? Count(promptDetails, "cache_write_tokens") ??
            Count(promptDetails, "cache_creation_tokens");
        return new ProviderTokenUsage(total, derivedInput, cached, cacheWrite, uncached, output, reasoning);
    }

    /// <summary>Writes every persisted usage field; missing categories are explicit JSON nulls.</summary>
    public void ApplyTo(JsonObject target)
    {
        target["tokenCount"] = TotalTokenCount;
        Apply(target, "inputTokenCount", InputTokenCount);
        Apply(target, "cachedInputTokenCount", CachedInputTokenCount);
        Apply(target, "cacheWriteInputTokenCount", CacheWriteInputTokenCount);
        Apply(target, "uncachedInputTokenCount", UncachedInputTokenCount);
        Apply(target, "outputTokenCount", OutputTokenCount);
        Apply(target, "reasoningTokenCount", ReasoningTokenCount);
        Apply(target, "generationDurationMs", GenerationDurationMs);
    }

    private static void Apply(JsonObject target, string name, long? value)
    {
        if (value.HasValue) target[name] = value.Value;
        else target[name] = null;
    }
}
