using Agora.Storage;

namespace Agora.Execution;

// Preserve the distinction between automation sessions, ordinary drafts and child agents.
internal sealed class AutomationChatCatalog(SqliteConversationStore store, AutomationStore automation)
{
    private readonly Lazy<HashSet<string>> legacyTasks = new(store.LegacyTaskChats);
    private static string? StoredTask(StoredConversation chat) =>
        chat.Payload.Element.TryGetProperty("taskId", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String
            ? id.GetString() : null;

    // Older runs only carried their ownership in automation history.
    public string? TaskSource(StoredConversation chat)
    {
        if (StoredTask(chat) is { } owner) return owner;
        if (!legacyTasks.Value.Contains(chat.Id)) return null;
        return automation.History.FirstOrDefault(h => h.Kind == "task" && h.ConversationId == chat.Id)?.SourceId ?? "";
    }

    private IEnumerable<string> TaskChats() => automation.History.Where(h => h.Kind == "task").Select(h => h.ConversationId);

    // Both header and full-graph reads exclude sync-hidden rows in SQLite.
    // Direct access keeps drafts and child sessions, but never automation work.
    internal bool IsChat(StoredConversation chat) => IsChat(chat, TaskChats());

    private bool IsChat(StoredConversation chat, IEnumerable<string> tasks) =>
        StoredTask(chat) == null && !legacyTasks.Value.Contains(chat.Id) && !tasks.Contains(chat.Id);

    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null)
    {
        var excluded = TaskChats().Concat(legacyTasks.Value).ToHashSet();
        return store.ReadRemoteSessions(excluded, token, page, ids);
    }

    public IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false,
        int? limit = null)
    {
        if (limit is { } count)
        {
            var excluded = TaskChats().Concat(legacyTasks.Value).ToHashSet();
            return store.ReadConversations(creationOrder, requireContent, new ChatCatalogPage(count, excluded));
        }
        var chats = store.ReadConversations(creationOrder, requireContent);
        var tasks = TaskChats().ToHashSet();
        return chats.Where(chat => IsChat(chat, tasks)).ToArray();
    }
}
