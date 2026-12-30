using System.Text.Json.Nodes;

namespace Agora.Storage;

// One prepared edit lives for the duration of a single writer transaction.
// No SQL or published state changes until both the document and live guard pass.
internal sealed class ConversationSettingsEdit(JsonObject patch, StoredConversation? expected,
    string? model, string? systemPromptId, GenerationParameters? expectedGeneration, JsonObject? expectedSettings)
{
    internal bool TryPrepare(StoredConversation current, out JsonObject payload, out JsonObject settings)
    {
        if (expected != null && (expected.Id != current.Id || current.ModelId != expected.ModelId))
            throw new InvalidOperationException("Conversation model changed.");
        if (expectedGeneration != null && GenerationParameters.FromConversation(current) != expectedGeneration)
            throw new InvalidOperationException("Conversation changed.");
        payload = JsonNode.Parse(current.Payload.Json)!.AsObject();
        settings = payload["conversationSettings"] as JsonObject ?? new();
        if (expectedSettings != null && !JsonNode.DeepEquals(settings, expectedSettings)) return false;
        if (model != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            ArgumentNullException.ThrowIfNull(expected);
        }
        if (systemPromptId != null && current != expected) throw new InvalidOperationException("Conversation changed.");
        return true;
    }

    internal string Apply(JsonObject payload, JsonObject settings)
    {
        // A prompt selection and its companion generation settings commit together.
        // No field means unchanged. The empty ID restores the global default.
        if (systemPromptId != null) payload["systemPromptId"] = systemPromptId.Length == 0 ? null : systemPromptId;
        foreach (var entry in patch) settings[entry.Key] = entry.Value?.DeepClone();
        payload["conversationSettings"] = settings;
        return payload.ToJsonString();
    }
}
