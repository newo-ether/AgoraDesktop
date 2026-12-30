using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// One in-flight snapshot published to in-process display observers ahead of the
// durable checkpoint. The message payload is the cumulative patch the worker built.
public sealed record StreamingCheckpointUpdate(string ConversationId, string MessageId,
    StoredMessageStatus Status, JsonObjectPayload Patch)
{
    // Apply to the stored row first. Resolving tool references before merging
    // replaces the resolved segments with the checkpoint's reference-only list.
    public StoredMessage? ApplyTo(StoredMessage previous)
    {
        if (previous.Id != MessageId || previous.ConversationId != ConversationId ||
            previous.Status is not (StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or
                StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling)) return null;
        try
        {
            var payload = CheckpointPayloadMerge.Merge(previous.Payload.Json, Patch);
            return new StoredMessage(previous.Id, previous.ConversationId, previous.ParentId, previous.RunId,
                previous.RunSequence, previous.Role, Status, previous.Timestamp, previous.ModelName,
                previous.ConsumedAtPass, new JsonObjectPayload(payload));
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
