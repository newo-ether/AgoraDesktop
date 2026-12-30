using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.MediaPaths;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncFamilyRows;
using static Agora.Storage.SyncWireFacts;

namespace Agora.Storage;

internal sealed class SyncTreeCopies(SyncMetadataRows metadata, string mediaDirectory)
{
    internal string CloneSharedTree(SqliteTransaction tx, string id)
    {
        string copy = CloneSyncGraph(tx, id, null);
        var copies = new Dictionary<string, string> { [id] = copy };
        foreach (var child in SyncFamilyIds(tx, id).Skip(1))
            copies[child] = CloneSyncGraph(tx, child, null, copies[AgentParent(ReadConversation(tx, child, true))!]);
        return copy;
    }

    internal void PreserveUnseen(SqliteTransaction tx, string root, string source, IReadOnlyList<StoredMessage> rows,
        Dictionary<(int Kind, string Local), SyncBinding> bindings, HashSet<string> seen, HashSet<string>? removed = null)
    {
        // An inbound deletion can race a local rewrite before capture rotates its ID.
        // Check the last published fact, without exporting or rebinding the local graph.
        bool full = ScalarLong(tx, "SELECT count(*) FROM sync_full WHERE root=$r", ("$r", root)) != 0;
        var unseen = new HashSet<string>();
        foreach (var row in rows)
        {
            if (removed != null && !removed.Contains(row.Id)) continue;
            if (seen.Contains(row.Id) && bindings.TryGetValue((0, row.RunId), out var run))
            {
                var stored = bindings[(1, row.Id)];
                var parent = row.ParentId == null ? null : bindings.GetValueOrDefault((1, row.ParentId))?.Portable;
                var fact = MessageFact(row, stored.Portable, parent, run.Portable, full);
                if ((row.ParentId == null || parent != null) && Commitment(fact).AsSpan().SequenceEqual(stored.Commitment))
                    continue;
            }
            unseen.Add(row.Id);
        }
        if (unseen.Count == 0) return;
        string copy = CloneSyncGraph(tx, source, unseen);
        Execute(tx, "INSERT INTO sync_recovery(root,conversation_id) VALUES($r,$c)", ("$r", root), ("$c", copy));
    }

    // Managed files are immutable. The clone owns ordinary message references
    // checked by retention.ReclaimMedia in its guarded scan even after the source is purged.
    // Recovery deliberately drops edges to old history; unseen text cannot revive it.
    private string CloneSyncGraph(SqliteTransaction tx, string source, HashSet<string>? only, string? parent = null)
    {
        var chat = ReadConversation(tx, source, true) ?? throw new InvalidOperationException("Missing source.");
        var messages = ReadMessages(tx, source).Where(m => only == null || only.Contains(m.Id)).ToArray();
        if (messages.Length == 0 && parent == null) throw new InvalidOperationException("No history available.");
        var owners = messages.Select(m => m.RunId).ToHashSet();
        var runs = ReadRuns(tx, source).Where(r => only == null || owners.Contains(r.Id)).ToArray();
        if (runs.Any(r => r.IsLive)) throw new InvalidOperationException("Conversation is busy.");
        if (only == null)
        {
            var paths = new HashSet<string>(MediaComparer);
            MediaRetention.CollectMedia(tx, paths, source);
            foreach (var path in paths) CheckMediaPath(path, mediaDirectory);
        }

        static string Fresh() => Guid.NewGuid().ToString("N");
        string id = Fresh();
        var runIds = runs.ToDictionary(r => r.Id, _ => Fresh());
        var messageIds = messages.ToDictionary(m => m.Id, m => new[] { "compact_", "tool_", "result_" }
            .FirstOrDefault(prefix => m.Id.StartsWith(prefix, StringComparison.Ordinal)) + Fresh());
        static string? Map(Dictionary<string, string> ids, string? key) => key == null ? null : ids.GetValueOrDefault(key);
        long now = metadata.SyncNow;
        var meta = only == null ? JsonNode.Parse(chat.Payload.Json)!.AsObject() : new JsonObject();
        foreach (var name in new[] { "isPinned", "agoraDesktopArchivedLoops", "selectedBranchesJson", "selectedRunBranchesJson", "draft",
                                     "parentConversationId", "taskId", "draftText", "draftAttachments", "subagentReceipts" })
            meta.Remove(name);
        meta["origin"] = parent == null ? "user" : "subagent";
        if (parent != null)
        {
            meta["parentConversationId"] = parent;
            foreach (var key in new[] { "subagentResultId", "subagentResultStatus", "subagentResultJson", "subagentDeliveredResultId" })
                meta.Remove(key);
        }
        InsertConversation(tx, new(id, chat.Title, chat.ModelId, now, now,
            payload: new JsonObjectPayload(meta.ToJsonString())));
        foreach (var run in runs)
            InsertRun(tx, new(runIds[run.Id], id, Map(runIds, run.ParentRunId), run.Status, run.CurrentPass,
                run.StartedAt, run.LastCheckpointAt, run.StopRequestedAt, run.EndedAt, run.EndReason, run.Payload));
        foreach (var row in messages)
        {
            var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
            if (payload["segments"] is JsonArray segments)
                foreach (var segment in segments.OfType<JsonObject>())
                    if (segment["toolRoundId"]?.ToString() is { } old)
                    {
                        if (messageIds.TryGetValue(old, out var mapped)) segment["toolRoundId"] = mapped;
                        else segment.Remove("toolRoundId");
                    }
            InsertMessage(tx, new(messageIds[row.Id], id, Map(messageIds, row.ParentId), runIds[row.RunId],
                row.RunSequence, row.Role, row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass,
                new JsonObjectPayload(payload.ToJsonString())));
        }
        CopySelection(SelectionKind.Run, runIds);
        CopySelection(SelectionKind.Message, messageIds);
        return id;

        void CopySelection(SelectionKind table, Dictionary<string, string> ids)
        {
            foreach (var edge in ReadSelections(tx, table, source))
                if (ids.TryGetValue(edge.ChildId, out var child) && (edge.ParentId == null || ids.ContainsKey(edge.ParentId)))
                    WriteSelection(tx, table, id, new BranchSelection(Map(ids, edge.ParentId), child));
        }
    }
}
