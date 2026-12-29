using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed record GenerationParameters(int? ContextWindow = null, double? Temperature = null, int? MaxTokens = null,
    double? TopP = null, double? FrequencyPenalty = null, double? PresencePenalty = null)
{
    public static readonly string[] Fields = ["contextWindow", "temperature", "maxTokens", "topP", "frequencyPenalty", "presencePenalty"];
    public static readonly int[] ContextPresets = [4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576];
    public static readonly int[] OutputPresets = [256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072];

    public static GenerationParameters FromConversation(StoredConversation conversation) =>
        conversation.Payload.Element.TryGetProperty("conversationSettings", out var settings) ? Read(settings) : new();

    public static GenerationParameters Read(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return new();
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Generation parameters must be an object.");
        double? Number(string key)
        {
            if (!value.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null) return null;
            if (field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out double number) || !double.IsFinite(number))
                throw new InvalidDataException("Invalid generation parameter: " + key);
            return number;
        }
        int? Integer(string key)
        {
            var number = Number(key);
            if (number is null) return null;
            if (number < 1 || number > int.MaxValue || number != Math.Truncate(number.Value))
                throw new InvalidDataException("Invalid generation parameter: " + key);
            return (int)number.Value;
        }
        var result = new GenerationParameters(Integer("contextWindow"), Number("temperature"), Integer("maxTokens"),
            Number("topP"), Number("frequencyPenalty"), Number("presencePenalty"));
        result.Validate(); return result;
    }

    public void Validate()
    {
        if (ContextWindow is <= 0 || MaxTokens is <= 0 || !Within(Temperature, 0, 2) || !Within(TopP, 0, 1) ||
            !Within(FrequencyPenalty, -2, 2) || !Within(PresencePenalty, -2, 2))
            throw new InvalidDataException("Generation parameters are outside their supported ranges.");
    }
    private static bool Within(double? value, double min, double max) => value is null || double.IsFinite(value.Value) && value >= min && value <= max;
    public JsonObject ToJson() => new()
    {
        ["contextWindow"] = ContextWindow, ["temperature"] = Temperature, ["maxTokens"] = MaxTokens,
        ["topP"] = TopP, ["frequencyPenalty"] = FrequencyPenalty, ["presencePenalty"] = PresencePenalty
    };
    public GenerationParameters Inherit(GenerationParameters defaults) => new(ContextWindow ?? defaults.ContextWindow,
        Temperature ?? defaults.Temperature, MaxTokens ?? defaults.MaxTokens, TopP ?? defaults.TopP,
        FrequencyPenalty ?? defaults.FrequencyPenalty, PresencePenalty ?? defaults.PresencePenalty);
    public static int NormalizeContext(int value) => value <= 0 ? 262144 : Math.Clamp(value <= 100 ? checked(value * 1024) : value, 4096, 1048576);
}

public sealed partial class SqliteConversationStore
{
    public void SetConversationGenerationParameters(string conversationId, GenerationParameters parameters, long at)
    {
        parameters.Validate();
        PatchConversationSettings(conversationId, parameters.ToJson(), at, true);
    }

    public JsonObject? ReadConversationSettings(string id)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            if (ReadConversation(transaction, id) is not { } chat) return null;
            return JsonNode.Parse(chat.Payload.Json)?["conversationSettings"] as JsonObject ?? new();
        }
    }

    public void PatchConversationSettings(string conversationId, JsonObject patch, long at, bool requireIdle = false,
        StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null) =>
        TryPatchConversationSettings(conversationId, patch, at, null, requireIdle, expected, model, systemPromptId, expectedGeneration);

    // A prepared compound edit can be recalculated on a different settings
    // document. Refuse it before touching the model or other conversation fields.
    public bool TryPatchConversationSettings(string conversationId, JsonObject patch, long at, JsonObject? expectedSettings,
        bool requireIdle = false, StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var current = ReadConversation(transaction, conversationId) ?? throw new InvalidOperationException("Conversation no longer exists.");
            if (expected != null && (expected.Id != conversationId || current.ModelId != expected.ModelId))
                throw new InvalidOperationException("Conversation model changed.");
            if (expectedGeneration != null && GenerationParameters.FromConversation(current) != expectedGeneration)
                throw new InvalidOperationException("Conversation changed.");
            var payload = JsonNode.Parse(current.Payload.Json)!.AsObject();
            var settings = payload["conversationSettings"] as JsonObject ?? new();
            if (expectedSettings != null && !JsonNode.DeepEquals(settings, expectedSettings)) return false;
            if (model != null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(model);
                ArgumentNullException.ThrowIfNull(expected);
                Execute(transaction, "UPDATE conversations SET model_id=$model WHERE id=$id", ("$model", model), ("$id", conversationId));
            }
            if (systemPromptId != null && current != expected) throw new InvalidOperationException("Conversation changed.");
            if ((requireIdle || systemPromptId != null) && ReadRuns(transaction, conversationId).Any(run => run.IsLive)) throw new InvalidOperationException("Wait for generation to finish before changing parameters.");
            // A prompt selection and its companion generation settings commit together.
            // No field means unchanged. The empty ID restores the global default.
            if (systemPromptId != null) payload["systemPromptId"] = systemPromptId.Length == 0 ? null : systemPromptId;
            foreach (var entry in patch) settings[entry.Key] = entry.Value?.DeepClone();
            payload["conversationSettings"] = settings;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", conversationId));
            CommitChange(transaction, conversationId);
            return true;
        }
    }
}
