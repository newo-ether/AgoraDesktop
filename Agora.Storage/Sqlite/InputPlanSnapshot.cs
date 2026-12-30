using static Agora.Storage.StoredPayloadFields;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

internal static class InputPlanSnapshot
{
    internal static StoredMessage Apply(StoredConversation owner, StoredMessage input,
        IEnumerable<StoredMessage> predecessors)
    {
        JsonNode? todos = new JsonArray(), goal = null;
        foreach (var row in predecessors)
        {
            var body = row.Payload.Element;
            if (StringField(body, "planSnapshotJson") is { } raw && JsonNode.Parse(raw) is JsonObject snapshot)
            {
                todos = snapshot["todos"] ?? todos;
                if (snapshot["clearGoal"]?.GetValue<bool>() == true) goal = null;
                else goal = snapshot["goal"] ?? goal;
            }
            if (!row.Id.StartsWith("result_", StringComparison.Ordinal) ||
                !body.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in segments.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || StringField(part, "toolState") != "succeeded" ||
                    StringField(part, "toolResult") is not { } result) continue;
                try
                {
                    switch (StringField(part, "toolName"))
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
        var actualTodos = JsonNode.Parse(StringField(current, "todoJson") ?? "[]");
        var actualGoal = JsonNode.Parse(StringField(current, "goalJson") ?? "null");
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
