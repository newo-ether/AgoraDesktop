using Agora.Runtime;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.Json;
using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncFamilyRows;

namespace Agora.Storage;

internal sealed class AgentTransactions(ConversationWriter session)
{
    private StoredConversation RequireToolPass(SqliteTransaction tx, RunEffectIdentity owner)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM runs WHERE conversation_id=$c AND id=$id AND current_pass=$pass AND status=0 AND active_slot=1",
            ("$c", owner.ConversationId), ("$id", owner.RunId), ("$pass", owner.Pass)) != 1)
            throw new InvalidOperationException("The tool pass is no longer active.");
        return ReadConversation(tx, owner.ConversationId) ?? throw new InvalidOperationException("Conversation is missing.");
    }

    internal void RequireAgentOwner(RunEffectIdentity owner)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            if (AgentParent(RequireToolPass(tx, owner)) != null) throw new InvalidOperationException("Nested delegation is unavailable.");
        }
    }

    internal StoredConversation? ReadChatHeader(string id) => ReadChatMessage(id, null)?.Chat;

    // Outer null means the chat is absent or hidden. A visible chat can lack
    // the requested row. Check both against the same SQLite read snapshot.
    internal (StoredConversation Chat, StoredMessage? Message)? ReadChatMessage(string id, string? messageId)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            var chat = ReadConversation(tx, id);
            if (chat == null) return null;
            return (chat, messageId == null ? null : ReadMessage(tx, id, messageId));
        }
    }

    internal bool IsAgent(string id) => AgentParent(ReadChatHeader(id)) != null;

    internal void SetPlan(RunEffectIdentity owner, bool goal, string? value)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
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
            session.CommitChange(tx, chat.Id);
        }
    }

    internal StoredConversation[] ReadAgents(string parent)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            return AgentIds(tx, parent).Select(id => ReadConversation(tx, id)!).ToArray();
        }
    }

    internal void CreateAgent(RunEffectIdentity owner, string id, string title, string model, int limit)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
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
            session.CommitChange(tx, id);
        }
    }

    internal bool HasPendingAgentResult(string parent, string id, string result)
    {
        var chat = ReadChatHeader(id);
        return AgentParent(chat) == parent && chat!.Payload.Element.TryGetProperty("subagentResultId", out var current) &&
            current.ToString() == result && (!chat.Payload.Element.TryGetProperty("subagentDeliveredResultId", out var delivered) ||
            delivered.ToString() != result);
    }

    internal void DismissAgentResult(string parent, string id, string result)
    {
        lock (session.Gate)
        {
            if (!HasPendingAgentResult(parent, id, result)) return;
            using var tx = session.Connection.BeginTransaction();
            AckAgentResults(tx, parent, JsonSerializer.SerializeToElement(new Dictionary<string,string> { [id] = result }),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            session.CommitChange(tx, parent);
        }
    }
}
