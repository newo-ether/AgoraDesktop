namespace Agora.Execution;

public sealed record SubagentSummary(string Id, string Title, string? ModelId, string ParentConversationId,
    string Status, string? ErrorText = null, string? ErrorCode = null);
