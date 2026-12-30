using Agora.Storage;

namespace Agora.Execution;

// The user may replace the system prompt or remove a displayed summary.
// Graph, provider, and profile mutation remain outside this surface.
public interface IConversationContextActions
{
    string? ReadConversationSystemPromptId(string conversationId);
    Task SetConversationSystemPromptAsync(string conversationId, string? promptId, CancellationToken token = default);
    Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null);
    ContextUsage EmptyContextUsage();
}
