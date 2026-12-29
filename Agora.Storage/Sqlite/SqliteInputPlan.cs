using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Admission already holds the write transaction and has validated the parent chain.
    // Only this new user row may receive a delta. Never amend previously replayed rows.
    private StoredMessage WithInputPlan(SqliteTransaction transaction, StoredConversation owner, StoredMessage input,
        IReadOnlyDictionary<string, AdmissionEdge> edges, Dictionary<string, StoredMessage> rows)
    {
        if (input.Role != StoredMessageRole.User || input.ParentId == null || ProtocolResult(input) ||
            input.Id.StartsWith("result_", StringComparison.Ordinal) ||
            input.Payload.Element.TryGetProperty("planSnapshotJson", out _)) return input;
        var path = new Stack<string>();
        for (string? id = input.ParentId; id != null; )
        {
            var prior = edges[id];
            path.Push(id);
            if (id.StartsWith("compact_", StringComparison.Ordinal) && prior.Status == StoredMessageStatus.Success) break;
            id = prior.ParentId;
            if (id == null) return input;
        }
        // Normal histories without compaction never need to deserialize earlier messages.
        // Read the compacted suffix in one batch and retain admission-local predecessors.
        var missing = path.Where(id => !rows.ContainsKey(id)).ToArray();
        if (missing.Length != 0)
        {
            using var command = Command(transaction, MessageSelect + " AND id IN (SELECT value FROM json_each($ids))",
                ("$c", input.ConversationId), ("$ids", JsonSerializer.Serialize(missing)));
            foreach (var prior in ReadMessageRows(command)) rows.Add(prior.Id, prior);
        }
        JsonNode? todos = new JsonArray(), goal = null;
        foreach (var id in path)
        {
            var row = rows[id];
            var body = row.Payload.Element;
            if (PlanField(body, "planSnapshotJson") is { } raw && JsonNode.Parse(raw) is JsonObject snapshot)
            {
                todos = snapshot["todos"] ?? todos;
                if (snapshot["clearGoal"]?.GetValue<bool>() == true) goal = null;
                else goal = snapshot["goal"] ?? goal;
            }
            if (!row.Id.StartsWith("result_", StringComparison.Ordinal) ||
                !body.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in segments.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || PlanField(part, "toolState") != "succeeded" ||
                    PlanField(part, "toolResult") is not { } result) continue;
                try
                {
                    switch (PlanField(part, "toolName"))
                    {
                        case "todo_read" or "todo_update":
                            if (JsonNode.Parse(result) is JsonArray list) todos = list;
                            break;
                        case "goal_read" or "goal_update":
                            var parsed = JsonNode.Parse(result);
                            if (parsed == null || parsed is JsonObject) goal = parsed;
                            break;
                    }
                }
                catch (JsonException) { /* Truncated results prove no change. */ }
            }
        }

        var current = owner.Payload.Element;
        var actualTodos = JsonNode.Parse(PlanField(current, "todoJson") ?? "[]");
        var actualGoal = JsonNode.Parse(PlanField(current, "goalJson") ?? "null");
        var delta = new JsonObject();
        if (!JsonNode.DeepEquals(todos, actualTodos)) delta["todos"] = actualTodos;
        if (!JsonNode.DeepEquals(goal, actualGoal))
        {
            if (actualGoal == null) delta["clearGoal"] = true;
            else delta["goal"] = actualGoal;
        }
        if (delta.Count == 0) return input;
        var payload = JsonNode.Parse(input.Payload.Json)!.AsObject();
        payload["planSnapshotJson"] = delta.ToJsonString();
        return new(input.Id, input.ConversationId, input.ParentId, input.RunId, input.RunSequence,
            input.Role, input.Status, input.Timestamp, input.ModelName, input.ConsumedAtPass, new(payload.ToJsonString()));
    }
}
