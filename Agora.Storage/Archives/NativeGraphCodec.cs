using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;

namespace Agora.Storage;

// Android wire names are kept in opaque payloads; lifecycle/identity fields have one typed owner.
internal static class NativeGraphCodec
{
    public static StoredConversation Conversation(JsonElement row) => new(Required(row, "id"), Text(row, "title"),
        Optional(row, "modelId"), Number(row, "lastUpdated"), Number(row, "dataChangedAt", Number(row, "lastUpdated")),
        payload: new JsonObjectPayload(row.GetRawText()));

    public static StoredRun Run(JsonElement row)
    {
        var status = Text(row, "status", "COMPLETED") switch
        {
            "ACTIVE" => RunStatus.Active, "STOPPING" => RunStatus.Stopping, "COMPLETED" => RunStatus.Completed,
            "STOPPED" => RunStatus.Stopped, "FAILED" => RunStatus.Failed, _ => throw new InvalidDataException("Unknown archived Run status.")
        };
        bool recovered = status is RunStatus.Active or RunStatus.Stopping;
        var reason = Optional(row, "endReason") switch
        {
            null => status == RunStatus.Failed ? RunEndReason.ProviderError : status == RunStatus.Stopped ? RunEndReason.UserStopped : RunEndReason.ModelCompleted,
            "MODEL_COMPLETED" => RunEndReason.ModelCompleted, "USER_STOPPED" => RunEndReason.UserStopped,
            "PROCESS_RECOVERED" => RunEndReason.ProcessRecovered, "PROVIDER_ERROR" => RunEndReason.ProviderError,
            _ => throw new InvalidDataException("Unknown archived Run end reason.")
        };
        long started = Number(row, "startedAt");
        long checkpoint = Number(row, "lastCheckpointAt", started);
        return new(Required(row, "id"), Required(row, "conversationId"), Optional(row, "parentRunId"),
            recovered ? RunStatus.Stopped : status, checked((int)Number(row, "currentPass")), started, checkpoint,
            NullableNumber(row, "stopRequestedAt"), NullableNumber(row, "endedAt") ?? checkpoint,
            recovered ? RunEndReason.ProcessRecovered : reason, new JsonObjectPayload(row.GetRawText()));
    }

    public static StoredMessage Message(JsonElement row, string? legacyRun = null, long? legacySequence = null)
    {
        string statusText = Text(row, "status", "SUCCESS");
        var status = statusText switch
        {
            "TRANSCRIBING" => StoredMessageStatus.Transcribing, "SENDING" => StoredMessageStatus.Sending,
            "THINKING" => StoredMessageStatus.Thinking, "TOOL_CALLING" => StoredMessageStatus.ToolCalling,
            "SUCCESS" => StoredMessageStatus.Success, "STOPPED" => StoredMessageStatus.Stopped,
            "ERROR" => StoredMessageStatus.Error, _ => throw new InvalidDataException("Unknown archived message status.")
        };
        var role = Text(row, "participant", "MODEL") switch
        {
            "USER" => StoredMessageRole.User, "MODEL" => StoredMessageRole.Model, "ERROR" => StoredMessageRole.Error,
            _ => throw new InvalidDataException("Unknown archived message participant.")
        };
        var payload = JsonNode.Parse(row.GetRawText())!.AsObject();
        if (payload["agoraDesktopPayload"] is JsonObject original)
        {
            foreach (var pair in original) payload[pair.Key] = pair.Value?.DeepClone();
            payload.Remove("agoraDesktopPayload");
        }
        else if (Optional(row, "toolCallJson") is { } raw)
        {
            var segments = JsonNode.Parse(raw);
            if (segments is JsonArray array) payload["segments"] = array;
            else if (segments is JsonObject tool)
                payload["segments"] = new JsonArray(new JsonObject { ["type"] = "tool", ["toolName"] = tool["toolName"]?.DeepClone(),
                    ["toolCallId"] = tool["toolCallId"]?.DeepClone(), ["toolArgs"] = tool["arguments"]?.DeepClone(),
                    ["toolResult"] = tool["result"]?.DeepClone(), ["toolState"] = "succeeded" });
            else throw new InvalidDataException("Malformed archived tool payload.");
        }
        payload["text"] ??= "";
        return new(Required(row, "id"), Required(row, "conversationId"), Optional(row, "parentId"),
            legacyRun ?? Required(row, "runId"), legacySequence ?? Number(row, "runSequence"), role, status,
            Number(row, "timestamp"), Optional(row, "modelName"), NullableNumber(row, "consumedAtPass") is { } pass ? checked((int)pass) : null,
            new JsonObjectPayload(payload.ToJsonString()));
    }

    public static IEnumerable<BranchSelection> Selections(JsonElement row, string field)
    {
        if (Optional(row, field) is not { } raw) yield break;
        using var document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Malformed archived selections.");
        foreach (var edge in document.RootElement.EnumerateObject())
            yield return new(edge.Name == "null" ? null : edge.Name, edge.Value.GetString() ?? throw new InvalidDataException("Invalid selection child."));
    }
    public static string LegacyRunId(string conversation, string kind, string message)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes($"legacy-run:{conversation}:{kind}:{message}"));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30); hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }
    public static JsonObject ExportConversation(StoredConversation row, IReadOnlyList<BranchSelection> messages, IReadOnlyList<BranchSelection> runs)
    {
        var result = JsonNode.Parse(row.Payload.Json)!.AsObject();
        result["id"] = row.Id; result["title"] = row.Title; result["modelId"] = row.ModelId;
        result["lastUpdated"] = row.LastUpdated; result["dataChangedAt"] = row.DataChangedAt;
        result["selectedBranchesJson"] = EncodeSelections(messages); result["selectedRunBranchesJson"] = EncodeSelections(runs);
        result.Remove("hasUnreadGeneration");
        return result;
    }
    public static JsonObject ExportRun(StoredRun row)
    {
        var result = JsonNode.Parse(row.Payload.Json)!.AsObject();
        result["id"] = row.Id; result["conversationId"] = row.ConversationId; result["parentRunId"] = row.ParentRunId;
        result["status"] = row.Status.ToString().ToUpperInvariant(); result["currentPass"] = row.CurrentPass;
        result["startedAt"] = row.StartedAt; result["lastCheckpointAt"] = row.LastCheckpointAt;
        result["stopRequestedAt"] = row.StopRequestedAt; result["endedAt"] = row.EndedAt;
        result["endReason"] = row.EndReason switch { RunEndReason.ModelCompleted => "MODEL_COMPLETED", RunEndReason.UserStopped => "USER_STOPPED",
            RunEndReason.ProcessRecovered => "PROCESS_RECOVERED", RunEndReason.ProviderError => "PROVIDER_ERROR", _ => null };
        return result;
    }
    public static JsonObject ExportMessage(StoredMessage row)
    {
        var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
        if (payload.TryGetPropertyValue("agoraDesktopPayload", out var originalNode) && originalNode is JsonObject original)
            payload = (JsonObject)original.DeepClone();
        var result = (JsonObject)payload.DeepClone();
        result["agoraDesktopPayload"] = payload;
        result["id"] = row.Id; result["conversationId"] = row.ConversationId; result["parentId"] = row.ParentId;
        result["runId"] = row.RunId; result["runSequence"] = row.RunSequence; result["consumedAtPass"] = row.ConsumedAtPass;
        result["participant"] = row.Role.ToString().ToUpperInvariant(); result["timestamp"] = row.Timestamp; result["modelName"] = row.ModelName;
        result["status"] = row.Status == StoredMessageStatus.ToolCalling ? "TOOL_CALLING" : row.Status.ToString().ToUpperInvariant();
        result["text"] ??= "";
        if (result["segments"] is JsonArray segments) result["toolCallJson"] = segments.ToJsonString();
        result.Remove("segments");
        return result;
    }
    private static string EncodeSelections(IEnumerable<BranchSelection> edges) => JsonSerializer.Serialize(
        edges.ToDictionary(edge => edge.ParentId ?? "null", edge => edge.ChildId, StringComparer.Ordinal));
    public static string Required(JsonElement row, string name) => Optional(row, name) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidDataException("Missing native graph field: " + name);
    public static string Text(JsonElement row, string name, string fallback = "") => Optional(row, name) ?? fallback;
    public static string? Optional(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;
    public static long Number(JsonElement row, string name, long fallback = 0) => NullableNumber(row, name) ?? fallback;
    private static long? NullableNumber(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt64() : null;
}
