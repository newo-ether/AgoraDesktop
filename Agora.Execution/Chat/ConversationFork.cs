using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using static Agora.Execution.DesktopRuntime;

namespace Agora.Execution;

internal static class ConversationFork
{
    internal static DurableGraphSnapshot Build(DurableGraphSnapshot source, string? throughMessageId)
    {
        var path = SelectedMessages(source).ToArray();
        if (throughMessageId is not null)
        {
            int index = Array.FindIndex(path, row => row.Id == throughMessageId && IsVisibleMessage(row));
            if (index < 0) throw new InvalidOperationException("Fork target is no longer selected.");
            path = path[..(index + 1)];
        }
        if (path.Length == 0) throw new InvalidOperationException("Conversation has no completed Run.");
        // Resolve each ancestor at most once. A long single-branch history must
        // neither rescan the run table for each parent nor recurse on the stack.
        var byId = source.Runs.ToDictionary(run => run.Id, StringComparer.Ordinal);
        var runs = new Dictionary<string, StoredRun>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ancestry = new Stack<StoredRun>();
        foreach (var message in path)
        {
            string? cursor = message.RunId;
            while (cursor != null && !runs.ContainsKey(cursor))
            {
                if (!visiting.Add(cursor)) throw new InvalidDataException("Run ancestry is cyclic.");
                if (!byId.TryGetValue(cursor, out var run)) throw new InvalidDataException("Run is missing.");
                if (run.IsLive) throw new InvalidOperationException("Wait for generation to finish before forking.");
                ancestry.Push(run);
                cursor = run.ParentRunId;
            }
            while (ancestry.TryPop(out var ancestor)) runs.Add(ancestor.Id, ancestor);
            visiting.Clear();
        }
        var messages = path.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var children = source.Messages.ToLookup(row => row.ParentId);
        var pending = new Queue<string>(messages.Keys);
        while (pending.TryDequeue(out var parent))
            foreach (var row in children[parent].Where(row => runs.ContainsKey(row.RunId) && !IsVisibleMessage(row)))
                if (messages.TryAdd(row.Id, row)) pending.Enqueue(row.Id);
        if (messages.Values.Any(row => row.ParentId is { } parent && !messages.ContainsKey(parent)))
            throw new InvalidDataException("Selected message ancestry is incomplete.");
        string id = Guid.NewGuid().ToString("N");
        var runIds = runs.Keys.ToDictionary(key => key, _ => Guid.NewGuid().ToString("N"), StringComparer.Ordinal);
        var messageIds = messages.Keys.ToDictionary(key => key, key => ForkMessageId(key), StringComparer.Ordinal);
        var payload = JsonNode.Parse(source.Conversation.Payload.Json)!.AsObject();
        foreach (string key in new[] { "isPinned", "agoraDesktopArchivedLoops", "selectedBranchesJson", "selectedRunBranchesJson" }) payload.Remove(key);
        foreach (var key in new[] { "parentConversationId", "subagentResultJson", "subagentResultId", "subagentResultStatus", "subagentDeliveredResultId" })
            payload.Remove(key);
        payload["taskId"] = null; payload["origin"] = "user"; payload["graduated"] = false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var conversation = new StoredConversation(id, source.Conversation.Title, source.Conversation.ModelId, now, now,
            payload: new JsonObjectPayload(payload.ToJsonString()));
        var clonedRuns = runs.Values.Select(run => new StoredRun(runIds[run.Id], id,
            run.ParentRunId is { } parent ? runIds[parent] : null, run.Status, run.CurrentPass, run.StartedAt,
            run.LastCheckpointAt, run.StopRequestedAt, run.EndedAt, run.EndReason, run.Payload)).ToArray();
        var clonedMessages = messages.Values.Select(row => new StoredMessage(messageIds[row.Id], id,
            row.ParentId is { } parent ? messageIds[parent] : null, runIds[row.RunId], row.RunSequence, row.Role,
            row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass, RemapRoundReferences(row, messageIds))).ToArray();
        var selections = path.Select(row => new BranchSelection(row.ParentId is { } parent ? messageIds[parent] : null, messageIds[row.Id])).ToArray();
        var runSelections = clonedRuns.Select(run => new BranchSelection(run.ParentRunId, run.Id)).ToArray();
        var fork = new DurableGraphSnapshot(conversation, clonedRuns, clonedMessages, selections, runSelections);
        var selected = SelectedMessages(fork).ToArray();
        if (!selected.Take(path.Length).Select(row => row.Id).SequenceEqual(path.Select(row => messageIds[row.Id])) ||
            selected.Skip(path.Length).Any(row => IsVisibleMessage(row) || row.RunId != runIds[path[^1].RunId]))
            throw new InvalidDataException("Fork validation found a truncated selected path.");
        return fork;
    }

    private static string ForkMessageId(string source) => new[] { "tool_", "result_", "compact_" }
        .FirstOrDefault(prefix => source.StartsWith(prefix, StringComparison.Ordinal)) + Guid.NewGuid().ToString("N");

    private static JsonObjectPayload RemapRoundReferences(StoredMessage row, IReadOnlyDictionary<string, string> ids)
    {
        if (!row.Payload.Element.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array ||
            !segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty("toolRoundId", out var id) && id.ValueKind == JsonValueKind.String))
            return row.Payload;
        var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
        foreach (var item in payload["segments"]!.AsArray().OfType<JsonObject>())
        {
            if (item["toolRoundId"]?.ToString() is not { } source) continue;
            if (ids.TryGetValue(source, out string? target)) item["toolRoundId"] = target;
            else item.Remove("toolRoundId");
        }
        return new JsonObjectPayload(payload.ToJsonString());
    }
}
