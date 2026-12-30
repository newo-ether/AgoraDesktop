using Agora.Runtime;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.Json;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal static class AgentRows
{
    internal static string? AgentParent(StoredConversation? chat) =>
        chat != null && chat.Payload.Element.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.String &&
        origin.GetString() == "subagent" && chat.Payload.Element.TryGetProperty("parentConversationId", out var parent) &&
        parent.ValueKind == JsonValueKind.String ? parent.GetString() : null;

    internal static void WriteAgentFields(SqliteTransaction tx, string id, JsonObject payload, long at) =>
        Execute(tx, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at+1,$at) WHERE id=$id",
            ("$payload", payload.ToJsonString()), ("$at", at), ("$id", id));

    private const string ChildPredicate = "json_extract(payload,'$.origin')='subagent' AND json_extract(payload,'$.parentConversationId')=$parent";

    internal static List<string> AgentIds(SqliteTransaction tx, string parent)
    {
        using var query = Command(tx, "SELECT id FROM conversations WHERE " + ChildPredicate + " ORDER BY rowid", ("$parent", parent));
        using var reader = query.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    internal static void RecordAgentCompletion(SqliteTransaction tx, string id, RunStatus status, IEnumerable<StoredMessage> rows, long at)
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

    internal static void CommitAgentReceipts(SqliteTransaction tx, string parent, IEnumerable<StoredMessage> results, long at)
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

    internal static void AckAgentResults(SqliteTransaction tx, string parent, JsonElement receipts, long at)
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
