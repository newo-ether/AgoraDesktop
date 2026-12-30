using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private StoredConversation RequireToolPass(SqliteTransaction tx, RunEffectIdentity owner)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM runs WHERE conversation_id=$c AND id=$id AND current_pass=$pass AND status=0 AND active_slot=1",
            ("$c", owner.ConversationId), ("$id", owner.RunId), ("$pass", owner.Pass)) != 1)
            throw new InvalidOperationException("The tool pass is no longer active.");
        return ReadConversation(tx, owner.ConversationId) ?? throw new InvalidOperationException("Conversation is missing.");
    }

    public void RequireAgentOwner(RunEffectIdentity owner)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            if (AgentParent(RequireToolPass(tx, owner)) != null) throw new InvalidOperationException("Nested delegation is unavailable.");
        }
    }

    public StoredConversation? ReadChatHeader(string id) => ReadChatMessage(id, null)?.Chat;

    // Outer null means the chat is absent or hidden. A visible chat can lack
    // the requested row. Check both against the same SQLite read snapshot.
    public (StoredConversation Chat, StoredMessage? Message)? ReadChatMessage(string id, string? messageId)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            var chat = ReadConversation(tx, id);
            if (chat == null) return null;
            return (chat, messageId == null ? null : ReadMessage(tx, id, messageId));
        }
    }

    public static string? AgentParent(StoredConversation? chat) =>
        chat != null && chat.Payload.Element.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.String &&
        origin.GetString() == "subagent" && chat.Payload.Element.TryGetProperty("parentConversationId", out var parent) &&
        parent.ValueKind == JsonValueKind.String ? parent.GetString() : null;

    public bool IsAgent(string id) => AgentParent(ReadChatHeader(id)) != null;

    private void WriteAgentFields(SqliteTransaction tx, string id, JsonObject payload, long at) =>
        Execute(tx, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at+1,$at) WHERE id=$id",
            ("$payload", payload.ToJsonString()), ("$at", at), ("$id", id));

    public void SetPlan(RunEffectIdentity owner, bool goal, string? value)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var chat = RequireToolPass(tx, owner);
            var data = JsonNode.Parse(chat.Payload.Json)!.AsObject();
            data[goal ? "goalJson" : "todoJson"] = value;
            WriteAgentFields(tx, chat.Id, data, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using (var cmd = Command(tx, """
                SELECT m.root,m.member,m.plan FROM sync_members m JOIN sync_roots r ON r.root=m.root
                WHERE m.conversation_id=$id AND r.conversation_id IS NOT NULL
                """, ("$id", chat.Id)))
            {
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var root = reader.GetString(0);
                    var member = reader.GetString(1);
                    var plan = SyncPlan.Read(reader.GetString(2)).Observe(
                        data["todoJson"]?.GetValue<string>(), data["goalJson"]?.GetValue<string>(), goal);
                    reader.Close();
                    SaveMember(tx, root, member, chat.Id, plan);
                }
            }
            CommitChange(tx, chat.Id);
        }
    }

    private const string ChildPredicate = "json_extract(payload,'$.origin')='subagent' AND json_extract(payload,'$.parentConversationId')=$parent";

    private List<string> AgentIds(SqliteTransaction tx, string parent)
    {
        using var query = Command(tx, "SELECT id FROM conversations WHERE " + ChildPredicate + " ORDER BY rowid", ("$parent", parent));
        using var reader = query.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public StoredConversation[] ReadAgents(string parent)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return AgentIds(tx, parent).Select(id => ReadConversation(tx, id)!).ToArray();
        }
    }

    public void CreateAgent(RunEffectIdentity owner, string id, string title, string model, int limit)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var parent = RequireToolPass(tx, owner);
            if (AgentParent(parent) != null || AgentIds(tx, parent.Id).Count >= limit)
                throw new InvalidOperationException("Subagent limit reached or nested delegation requested.");
            var source = JsonNode.Parse(parent.Payload.Json)!;
            var data = new JsonObject
            {
                ["origin"] = "subagent", ["parentConversationId"] = parent.Id,
                ["systemPromptId"] = source["systemPromptId"]?.DeepClone(),
                ["conversationSettings"] = source["conversationSettings"]?.DeepClone()
            };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            InsertConversation(tx, new(id, title, model, now, now, payload: new(data.ToJsonString())));
            CommitChange(tx, id);
        }
    }

    private void RecordAgentCompletion(SqliteTransaction tx, string id, RunStatus status, IEnumerable<StoredMessage> rows, long at)
    {
        var chat = ReadConversation(tx, id);
        if (AgentParent(chat) == null) return;
        var message = rows.Where(m => m.Role == StoredMessageRole.Model && !m.Id.StartsWith("tool_", StringComparison.Ordinal)).MaxBy(m => m.RunSequence);
        var body = message?.Payload.Element;
        var text = body?.TryGetProperty("text", out var raw) == true && raw.ValueKind == JsonValueKind.String ? raw.GetString() : "";
        var failed = status == RunStatus.Failed;
        var error = failed && body?.TryGetProperty("statusDetail", out var detail) == true ? detail.ToString() : null;
        var code = failed && body?.TryGetProperty("errorCode", out var ec) == true ? ec.ToString() : null;
        var result = message?.Id ?? Guid.NewGuid().ToString("N");
        var state = failed ? "failed" : status == RunStatus.Stopped ? "stopped" : "completed";
        var data = JsonNode.Parse(chat!.Payload.Json)!.AsObject();
        data["subagentResultId"] = result;
        data["subagentResultStatus"] = state;
        data["subagentResultJson"] = JsonSerializer.Serialize(new { id = result, status = state, text, modelMessageId = message?.Id,
            errorText = error, errorCode = code });
        WriteAgentFields(tx, id, data, at);
    }

    private void CommitAgentReceipts(SqliteTransaction tx, string parent, IEnumerable<StoredMessage> results, long at)
    {
        foreach (var row in results)
        {
            if (!row.Payload.Element.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object || !segment.TryGetProperty("toolName", out var name) ||
                    name.ToString() is not ("agent_wait" or "wait_agents") ||
                    !segment.TryGetProperty("toolState", out var state) || state.ToString() != "succeeded" ||
                    !segment.TryGetProperty("toolResult", out var result)) continue;
                using var response = JsonDocument.Parse(result.GetString()!);
                if (!response.RootElement.TryGetProperty("subagent_receipts", out var receipts)) continue;
                AckAgentResults(tx, parent, receipts, at);
            }
        }
    }

    public bool HasPendingAgentResult(string parent, string id, string result)
    {
        var chat = ReadChatHeader(id);
        return AgentParent(chat) == parent && chat!.Payload.Element.TryGetProperty("subagentResultId", out var current) &&
            current.ToString() == result && (!chat.Payload.Element.TryGetProperty("subagentDeliveredResultId", out var delivered) ||
            delivered.ToString() != result);
    }

    public void DismissAgentResult(string parent, string id, string result)
    {
        lock (gate)
        {
            if (!HasPendingAgentResult(parent, id, result)) return;
            using var tx = connection.BeginTransaction();
            AckAgentResults(tx, parent, JsonSerializer.SerializeToElement(new Dictionary<string,string> { [id] = result }),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            CommitChange(tx, parent);
        }
    }

    private void AckAgentResults(SqliteTransaction tx, string parent, JsonElement receipts, long at)
    {
        foreach (var receipt in receipts.EnumerateObject())
        {
            var child = ReadConversation(tx, receipt.Name);
            if (AgentParent(child) != parent) throw new InvalidOperationException("Unknown child.");
            var data = JsonNode.Parse(child!.Payload.Json)!.AsObject();
            var result = receipt.Value.GetString() ?? throw new InvalidDataException("Missing result.");
            if (data["subagentResultId"]?.GetValue<string>() != result)
                throw new InvalidOperationException("Subagent result changed before delivery.");
            if (data["subagentDeliveredResultId"]?.GetValue<string>() == result) continue;
            data["subagentDeliveredResultId"] = result;
            WriteAgentFields(tx, receipt.Name, data, at);
        }
    }
}
