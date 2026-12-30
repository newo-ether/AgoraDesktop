using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public readonly record struct PeerChatChoice(string Id, string? Root, bool Enabled, long Revision);

public sealed record PeerChatDetails(string Status, string? Failure, DateTimeOffset? LastSynced,
    int? Files, long? Bytes)
{
    internal PeerChatChoice Choice { get; init; }
    public bool CanRetry => Status == "Sync blocked" && Failure != "busy";
    public bool DevicePaused { get; init; }
    public bool ChatEnabled => Status != "Paused" || DevicePaused;
}
