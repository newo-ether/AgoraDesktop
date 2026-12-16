using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public void SetArchivedLoops(IReadOnlyList<JsonElement> loops)
    {
        lock (gate)
        {
            var conversations = ReadConversations();
            var byConversation = loops.GroupBy(loop => NativeGraphCodec.Required(loop, "conversationId"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray());
            using var transaction = connection.BeginTransaction();
            foreach (var conversation in conversations)
            {
                var payload = JsonNode.Parse(conversation.Payload.Json)!.AsObject();
                if (byConversation.TryGetValue(conversation.Id, out var rows)) payload["agoraDesktopArchivedLoops"] = JsonSerializer.SerializeToNode(rows);
                else payload.Remove("agoraDesktopArchivedLoops");
                Execute(transaction, "UPDATE conversations SET payload=$payload WHERE id=$id", ("$payload", payload.ToJsonString()), ("$id", conversation.Id));
            }
            transaction.Commit();
        }
    }
}
