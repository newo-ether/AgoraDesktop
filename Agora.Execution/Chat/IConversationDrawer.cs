using Agora.Storage;

namespace Agora.Execution;

// All changes still pass the displayed row or pin state to the original
// mailbox commands. The drawer never acquires write access to a store.
public interface IConversationDrawer
{
    IReadOnlyList<HistoryHit> SearchDrawerMessages(string query, CancellationToken token);
    Task<bool> ToggleChatPinAsync(string id, bool expected);
    Task<bool> RenameChatAsync(StoredConversation conversation, string title,
        CancellationToken token = default, bool manual = true);
    Task<bool> GenerateChatTitleAsync(string id, CancellationToken token, bool automatic = false);
    Task DeleteConversationTreeAsync(StoredConversation expected);
}
