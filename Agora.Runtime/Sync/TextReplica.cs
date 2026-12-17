namespace Agora.Runtime.Sync;

// Portable committed text only. No account, tool, local media, selection or execution state.
public sealed record SyncRun(string Id, string? ParentId, int Status, long StartedAt, long EndedAt);
public sealed record SyncMessage(string Id, string? ParentId, string RunId, long Sequence, int Role,
    int Status, long Timestamp, string Text, string? Model);
public sealed record SyncChat(string Root, string Title, IReadOnlyList<SyncRun> Runs,
    IReadOnlyList<SyncMessage> Messages);
