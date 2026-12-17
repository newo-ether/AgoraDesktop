using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public void SetConversationSystemPrompt(StoredConversation expected, string? promptId, long at)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadConversation(transaction, expected.Id) != expected || ReadRuns(transaction, expected.Id).Any(run => run.IsLive))
                throw new InvalidOperationException("Conversation changed or is generating.");
            var payload = JsonNode.Parse(expected.Payload.Json)!.AsObject();
            payload["systemPromptId"] = promptId;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=$at WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", expected.Id));
            CommitChange(transaction, expected.Id);
        }
    }
}
