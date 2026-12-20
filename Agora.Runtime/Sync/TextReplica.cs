namespace Agora.Runtime.Sync;

// Path is private to the adapter. Only the hash and length are part of a signed manifest.
public sealed record SyncBlob(string Hash, long Size, string Path);

public sealed record SyncRun(string Id, string? ParentId, int Status, long StartedAt, long EndedAt);
public sealed record SyncMessage(string Id, string? ParentId, string RunId, long Sequence, int Role,
    int Status, long Timestamp, string Text, string? Model, string? Detail = null);
public sealed record SyncMember(string Id, string? Parent, string Title, IReadOnlyList<string> Runs, string Plan);

public sealed record SyncChat(string Root, string Title, IReadOnlyList<SyncRun> Runs,
    IReadOnlyList<SyncMessage> Messages, bool Full = false, IReadOnlyList<SyncBlob>? Blobs = null,
    IReadOnlyList<SyncMember>? Members = null, IReadOnlyDictionary<string, string>? Snapshots = null);
