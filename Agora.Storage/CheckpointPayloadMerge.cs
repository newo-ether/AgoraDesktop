using System.Text.Json.Nodes;

namespace Agora.Storage;

// Folds a streaming checkpoint patch into a stored message payload. The durable
// write and the in-memory display update must produce byte-identical payloads.
public static class CheckpointPayloadMerge
{
    private static readonly string[] AttemptFields =
    [
        "tokenCount", "inputTokenCount", "cachedInputTokenCount", "cacheWriteInputTokenCount",
        "uncachedInputTokenCount", "outputTokenCount", "reasoningTokenCount", "generationDurationMs",
        "thoughtTimeMs", "deepSeekCalls", "deepSeekThought", "errorCode", "statusDetail"
    ];

    public static string Merge(string messageJson, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(messageJson);
        ArgumentNullException.ThrowIfNull(patch);
        var root = JsonNode.Parse(messageJson)!.AsObject();
        // A retry baseline replaces optional attempt values even when a provider reports
        // no usage on the next attempt. Ordinary incremental patches retain merge semantics.
        if (patch.Element.TryGetProperty("retryAttempt", out var retry) && retry.TryGetInt32(out var attempt) &&
            patch.Element.TryGetProperty("segments", out _) &&
            (attempt > 0 || root["retryAttempt"] is JsonValue previous && previous.TryGetValue<int>(out var n) && n > 0))
        {
            foreach (var name in AttemptFields) root.Remove(name);
        }
        foreach (var field in patch.Element.EnumerateObject())
            root[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        return root.ToJsonString();
    }
}
