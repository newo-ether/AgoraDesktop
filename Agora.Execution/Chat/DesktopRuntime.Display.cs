using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public static bool IsVisibleMessage(StoredMessage row) => DisplayMessages.IsVisibleMessage(row);
    internal static bool HasRoundReferences(StoredMessage row) => DisplayMessages.HasRoundReferences(row);

    public static StoredMessage ResolveDisplayMessage(DurableGraphSnapshot graph, StoredMessage row) =>
        DisplayMessages.ResolveDisplayMessage(graph, row);

    internal static string FormatShareText(string title, IEnumerable<StoredMessage> rows) =>
        ConversationShare.FormatShareText(title, rows);

    public string ShareConversation(string conversationId, string? assistantMessageId = null) =>
        ConversationShare.ShareConversation(Store.ReadSnapshot(conversationId)
            ?? throw new InvalidOperationException("Conversation is missing."), assistantMessageId);
}
