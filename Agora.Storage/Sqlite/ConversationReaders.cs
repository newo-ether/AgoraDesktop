using System.Text.Json.Nodes;

namespace Agora.Storage;

// These views preserve the original store transaction per call. They never
// expose the connection, arbitrary command execution, lifetime or account keys.
public interface IConversationSnapshots
{
    DurableGraphSnapshot? ReadSnapshot(string conversationId);
}

public interface IConversationHeaders
{
    StoredConversation? ReadChatHeader(string id);
}

public interface IConversationMessages
{
    (StoredConversation Chat, StoredMessage? Message)? ReadChatMessage(string id, string? messageId);
}

public interface IConversationHistory
{
    IReadOnlyList<HistoryHit> SearchHistory(string query, int limit, HistoryFilter filter,
        Func<string, bool> citationMatches, CancellationToken token);
    HistoryBranch? ReadSelectedHistory(string conversation, string? owner, CancellationToken token,
        Func<IReadOnlyList<string>, IEnumerable<string>> page);
}

public interface IConversationSyncState : IConversationHeaders
{
    NewChatPolicy NewChatSync { get; }
    string? ActiveSyncRoot(string pair, string id);
    bool HasSyncBinding(string id);
}

public interface IConversationGraph : IConversationSnapshots, IConversationHeaders { }

public interface IChatPresentationStore : IConversationGraph, IConversationSyncState
{
    event Action<string>? Changed;
    IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token);
    bool MarkGenerationRead(StoredConversation presented, CancellationToken token = default);
}

public interface IAutomationCatalogStore : IConversationHeaders
{
    HashSet<string> LegacyTaskChats();
    IReadOnlyList<StoredConversation> ReadConversations(bool creationOrder = false, bool requireContent = false,
        ChatCatalogPage? page = null);
    IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(IReadOnlySet<string> tasks, CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null);
}

public interface IConversationContent : IConversationMessages, IConversationSnapshots { }

public interface ICompactStore : IConversationContent
{
    bool DeleteCompact(string conversationId, StoredMessage expected, long at);
}

// Generation and tool settings share optimistic patch conditions. Keep the
// compare-and-write operation inside its existing transaction.
public interface IConversationSettings : IConversationHeaders
{
    JsonObject? ReadConversationSettings(string id);
    bool PatchConversationSettings(string conversationId, JsonObject patch, long at, bool requireIdle = false,
        StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null, JsonObject? expectedSettings = null);
    void SetConversationSystemPrompt(StoredConversation expected, string? promptId, long at);
    void SetConversationGenerationParameters(string conversationId, GenerationParameters parameters, long at);
}

// The sync owner alone mutates grants. Catalog readers cannot grant or resume
// access, and a media request needs a live occurrence-specific binding.
public interface ISharedChatCatalog : IConversationHeaders
{
    string? ActiveSyncRoot(string pair, string id);
    IReadOnlyDictionary<string, string> SharedSync(string pair);
    IReadOnlyList<SyncItem> ListSyncItems(string pair);
}

public interface IAnswerMedia : IConversationMessages
{
    SqliteConversationStore.AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null, bool userVideo = false);
    string? RecentMedia(string root, string digest);
}
