using System.Text.Json;
using Agora.Runtime;

namespace Agora.Storage;

// Opaque object payloads retain unknown fields and compare exact durable representations.
public sealed record JsonObjectPayload
{
    private sealed class Parsed(JsonElement value) { public readonly JsonElement Value = value; }
    // Record equality compares instance fields, so the parsed tree lives beside
    // the instance instead of in one.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObjectPayload, Parsed> Cache = new();
    public string Json { get; }
    public JsonElement Element
    {
        get
        {
            // Callers read the same immutable payload repeatedly during render and
            // token estimation. Keep one parsed tree per instance instead of
            // re-parsing the whole document on every access.
            if (Cache.TryGetValue(this, out var ready)) return ready.Value;
            using var document = JsonDocument.Parse(Json);
            var created = new Parsed(document.RootElement.Clone());
            return Cache.GetValue(this, _ => created).Value;
        }
    }
    public JsonObjectPayload(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Payload must be a JSON object.", nameof(json));
        Json = document.RootElement.GetRawText();
    }
    public static JsonObjectPayload Empty { get; } = new("{}");
}

public enum StoredMessageRole { User, Model, Error }
public enum StoredMessageStatus { Transcribing, Sending, Thinking, ToolCalling, Success, Stopped, Error }

public sealed record StoredConversation
{
    public string Id { get; }
    public string Title { get; }
    public string? ModelId { get; }
    public long LastUpdated { get; }
    public long DataChangedAt { get; }
    public bool HasUnreadGeneration { get; }
    public JsonObjectPayload Payload { get; }
    public StoredConversation(string id, string title, string? modelId, long lastUpdated, long dataChangedAt,
        bool hasUnreadGeneration = false, JsonObjectPayload? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(title);
        if (modelId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        Id = id;
        Title = title;
        ModelId = modelId;
        LastUpdated = lastUpdated;
        DataChangedAt = dataChangedAt;
        HasUnreadGeneration = hasUnreadGeneration;
        Payload = payload ?? JsonObjectPayload.Empty;
    }
}

public sealed record StoredRun
{
    public string Id { get; }
    public string ConversationId { get; }
    public string? ParentRunId { get; }
    public RunStatus Status { get; }
    public int CurrentPass { get; }
    public long StartedAt { get; }
    public long LastCheckpointAt { get; }
    public long? StopRequestedAt { get; }
    public long? EndedAt { get; }
    public RunEndReason? EndReason { get; }
    public JsonObjectPayload Payload { get; }
    public bool IsLive => Status is RunStatus.Active or RunStatus.Stopping;
    public StoredRun(string id, string conversationId, string? parentRunId, RunStatus status, int currentPass,
        long startedAt, long lastCheckpointAt, long? stopRequestedAt = null, long? endedAt = null,
        RunEndReason? endReason = null, JsonObjectPayload? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        if (parentRunId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(parentRunId);
        ArgumentOutOfRangeException.ThrowIfNegative(currentPass);
        if (!Enum.IsDefined(status) || (endReason.HasValue && !Enum.IsDefined(endReason.Value)) ||
            ((status is RunStatus.Active or RunStatus.Stopping) ? endedAt is not null || endReason is not null
                : endedAt is null || endReason is null) || (status == RunStatus.Stopping && stopRequestedAt is null))
            throw new ArgumentException("Run lifecycle fields are inconsistent.");
        Id = id;
        ConversationId = conversationId;
        ParentRunId = parentRunId;
        Status = status;
        CurrentPass = currentPass;
        StartedAt = startedAt;
        LastCheckpointAt = lastCheckpointAt;
        StopRequestedAt = stopRequestedAt;
        EndedAt = endedAt;
        EndReason = endReason;
        Payload = payload ?? JsonObjectPayload.Empty;
    }
}

public sealed record StoredMessage
{
    public string Id { get; }
    public string ConversationId { get; }
    public string? ParentId { get; }
    public string RunId { get; }
    public long RunSequence { get; }
    public int? ConsumedAtPass { get; }
    public StoredMessageRole Role { get; }
    public StoredMessageStatus Status { get; }
    public long Timestamp { get; }
    public string? ModelName { get; }
    public JsonObjectPayload Payload { get; }
    public StoredMessage(string id, string conversationId, string? parentId, string runId, long runSequence,
        StoredMessageRole role, StoredMessageStatus status, long timestamp, string? modelName = null,
        int? consumedAtPass = null, JsonObjectPayload? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (parentId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(parentId);
        ArgumentOutOfRangeException.ThrowIfNegative(runSequence);
        if (!Enum.IsDefined(role) || !Enum.IsDefined(status) || consumedAtPass < 0 ||
            (consumedAtPass is not null && role != StoredMessageRole.User))
            throw new ArgumentException("Message role, status or consumed pass is invalid.");
        Id = id;
        ConversationId = conversationId;
        ParentId = parentId;
        RunId = runId;
        RunSequence = runSequence;
        ConsumedAtPass = consumedAtPass;
        Role = role;
        Status = status;
        Timestamp = timestamp;
        ModelName = modelName;
        Payload = payload ?? JsonObjectPayload.Empty;
    }
}

public sealed record BranchSelection(string? ParentId, string ChildId);

public sealed record StoredCheckpoint
{
    public string MessageId { get; }
    public StoredMessageStatus Status { get; }
    public JsonObjectPayload Patch { get; }
    public StoredCheckpoint(string messageId, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(patch);
        if (status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error))
            throw new ArgumentException("Terminal checkpoint must have a terminal status.", nameof(status));
        MessageId = messageId;
        Status = status;
        Patch = patch;
    }
}

public sealed class DurableGraphSnapshot
{
    public StoredConversation Conversation { get; }
    public IReadOnlyList<StoredRun> Runs { get; }
    public IReadOnlyList<StoredMessage> Messages { get; }
    public IReadOnlyList<BranchSelection> MessageSelections { get; }
    public IReadOnlyList<BranchSelection> RunSelections { get; }
    public DurableGraphSnapshot(StoredConversation conversation, IEnumerable<StoredRun> runs,
        IEnumerable<StoredMessage> messages, IEnumerable<BranchSelection> messageSelections, IEnumerable<BranchSelection> runSelections)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        Conversation = conversation;
        Runs = Array.AsReadOnly(runs.ToArray());
        Messages = Array.AsReadOnly(messages.ToArray());
        MessageSelections = Array.AsReadOnly(messageSelections.ToArray());
        RunSelections = Array.AsReadOnly(runSelections.ToArray());
    }
}
