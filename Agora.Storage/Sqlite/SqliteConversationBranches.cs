using static Agora.Storage.ConversationMediaReferences;
using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// A confirmation is bound to the graph shown when the dialog opened. A revoked and
// subsequently re-granted share has a different root even on the same device pair.
public sealed record BranchRemovalConfirmation(DurableGraphSnapshot Displayed, string? Pair, string? Root)
{
    internal void VerifyTransaction(SqliteTransaction transaction, string id,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<StoredRun> runs)
    {
        Verify(id, messages, runs);
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pair,root FROM sync_roots WHERE conversation_id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (reader.Read() ? reader.GetString(0) != Pair || reader.GetString(1) != Root
            : Pair != null || Root != null)
            throw new SyncScopeChangedException();
    }

    public void Verify(string id, IReadOnlyList<StoredMessage> messages, IReadOnlyList<StoredRun> runs)
    {
        if (id != Displayed.Conversation.Id || !Displayed.Messages.SequenceEqual(messages) ||
            !Displayed.Runs.SequenceEqual(runs))
            throw new InvalidOperationException("The conversation changed during deletion.");
    }
}

public static class MessageSubtree
{
    // Deletion admission and the write transaction must use the same definition
    // of a descendant, including protocol and hidden siblings.
    public static HashSet<string> Members(IReadOnlyList<StoredMessage> messages, string root)
    {
        if (!messages.Any(m => m.Id == root)) return [];
        var children = messages.ToLookup(row => row.ParentId);
        var result = new HashSet<string>(StringComparer.Ordinal) { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var parent))
            foreach (var row in children[parent])
                if (result.Add(row.Id)) pending.Enqueue(row.Id);
        return result;
    }
}

public sealed partial class SqliteConversationStore
{
    public bool SelectMessageBranch(string conversationId, StoredMessage expected, string childId,
        IReadOnlyList<BranchSelection> expectedSelections, long at)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var runs = ReadRuns(transaction, conversationId);
            if (runs.Any(run => run.IsLive) || ReadMessage(transaction, conversationId, expected.Id) != expected ||
                !SelectionsEqual(ReadSelections(transaction, "message_selections", conversationId), expectedSelections))
                throw new InvalidOperationException("Branch target changed or the conversation is busy.");
            var child = ReadMessage(transaction, conversationId, childId);
            if (child is null || child.ParentId != expected.ParentId || child.Role != expected.Role ||
                expected.ConversationId != conversationId ||
                child.Id.StartsWith("tool_", StringComparison.Ordinal) || expected.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                child.Id.StartsWith("result_", StringComparison.Ordinal) || expected.Id.StartsWith("result_", StringComparison.Ordinal) ||
                child.Role == StoredMessageRole.User && (HasToolSegments(child) || HasToolSegments(expected)) ||
                child.Id.StartsWith("compact_", StringComparison.Ordinal) || expected.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Branch selection requires an ordinary sibling.", nameof(childId));
            WriteSelection(transaction, "message_selections", conversationId, new(child.ParentId, child.Id));
            SelectRunAncestry(transaction, runs, child.RunId);
            TouchTree(transaction, conversationId, at, false);
            CommitChange(transaction, conversationId);
            return true;
        }
    }

    public bool DeleteMessageBranch(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> expectedSelections, long at, BranchRemovalConfirmation? confirmation = null)
    {
        if (expected.ConversationId != conversationId)
            throw new InvalidOperationException("Deletion target belongs to another conversation.");
        if (expected.Id.StartsWith("compact_", StringComparison.Ordinal))
            throw new ArgumentException("Compact deletion has target-only semantics.", nameof(expected));
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var messages = ReadMessages(transaction, conversationId);
            var runs = ReadRuns(transaction, conversationId);
            confirmation?.VerifyTransaction(transaction, conversationId, messages, runs);
            if (messages.All(row => row.Id != expected.Id)) return false;
            if (expected.ConversationId != conversationId || messages.Single(row => row.Id == expected.Id) != expected ||
                runs.Any(run => run.IsLive) || !SelectionsEqual(ReadSelections(transaction, "message_selections", conversationId), expectedSelections))
                throw new InvalidOperationException("Deletion target changed or the conversation is busy.");
            var removed = MessageSubtree.Members(messages, expected.Id);
            if (ReadConversation(transaction, conversationId) == null)
                throw new InvalidOperationException("Conversation is no longer visible.");
            bool shared = RecordBranchRemoval(transaction, conversationId, removed, removed.Count == messages.Count);
            if (removed.Count == messages.Count && !shared) return DeleteConversationTree(transaction, conversationId);
            var media = new HashSet<string>(MediaComparer);
            RemoveBranches(transaction, conversationId, messages, runs, removed, expected.ParentId, at, media);
            CommitChange(transaction, conversationId);
            ReclaimMedia(media);
            return true;
        }
    }

    private void RemoveBranches(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId,
        List<StoredMessage> messages, List<StoredRun> runs, HashSet<string> removed,
        string? parentId, long at, HashSet<string> media)
    {
        foreach (var row in messages)
            if (removed.Contains(row.Id)) ReadMessageMedia(row.Payload.Element, media);
        var survivingRunIds = messages.Where(row => !removed.Contains(row.Id)).Select(row => row.RunId).ToHashSet(StringComparer.Ordinal);
        var emptyRuns = runs.Where(run => !survivingRunIds.Contains(run.Id))
            .Select(run => run.Id).ToHashSet(StringComparer.Ordinal);
        // An empty ancestor is retained whenever a surviving Run still depends on it.
        bool changed;
        do
        {
            changed = false;
            foreach (var run in runs.Where(run => run.ParentRunId is not null && !emptyRuns.Contains(run.Id)))
                changed |= emptyRuns.Remove(run.ParentRunId!);
        } while (changed);
        var repaired = RepairMessageSelections(ReadSelections(transaction, "message_selections", conversationId), messages, removed);
        Execute(transaction, "DELETE FROM message_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in repaired) WriteSelection(transaction, "message_selections", conversationId, edge);
        var runEdges = RepairRunSelections(ReadSelections(transaction, "run_selections", conversationId), runs, emptyRuns);
        Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in runEdges) WriteSelection(transaction, "run_selections", conversationId, edge);
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        foreach (var id in removed) Execute(transaction, "DELETE FROM messages WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        EraseStaleSyncDetails(transaction, conversationId);
        foreach (var id in emptyRuns) Execute(transaction, "DELETE FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        var survivingRuns = runs.Where(run => !emptyRuns.Contains(run.Id)).ToArray();
        var replacement = repaired.SingleOrDefault(edge => edge.ParentId == parentId)?.ChildId;
        if (replacement is not null) SelectRunAncestry(transaction, survivingRuns, messages.Single(row => row.Id == replacement).RunId);
        TouchTree(transaction, conversationId, at, true);
    }

    private static bool HasToolSegments(StoredMessage message) => message.Payload.Element.TryGetProperty("segments", out var segments) &&
        segments.EnumerateArray().Any(segment => segment.TryGetProperty("type", out var type) && type.GetString() == "tool");

    private static IReadOnlyList<BranchSelection> RepairMessageSelections(IReadOnlyList<BranchSelection> edges,
        IReadOnlyList<StoredMessage> rows, HashSet<string> removed)
    {
        var result = new List<BranchSelection>();
        foreach (var edge in edges)
        {
            if (edge.ParentId is not null && removed.Contains(edge.ParentId)) continue;
            if (!removed.Contains(edge.ChildId)) { result.Add(edge); continue; }
            var old = rows.Single(row => row.Id == edge.ChildId);
            var siblings = rows.Where(row => row.ParentId == old.ParentId && row.Role == old.Role &&
                !row.Id.StartsWith("tool_", StringComparison.Ordinal) && !row.Id.StartsWith("result_", StringComparison.Ordinal) &&
                (row.Role == StoredMessageRole.Model || !HasToolSegments(row)))
                .OrderBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
            int index = Array.FindIndex(siblings, row => row.Id == old.Id);
            var replacement = index < 0 ? null : siblings.Skip(index + 1).FirstOrDefault(row => !removed.Contains(row.Id)) ??
                siblings.Take(index).LastOrDefault(row => !removed.Contains(row.Id));
            if (replacement is not null) result.Add(new(edge.ParentId, replacement.Id));
        }
        return result;
    }
    private static IReadOnlyList<BranchSelection> RepairRunSelections(IReadOnlyList<BranchSelection> edges,
        IReadOnlyList<StoredRun> rows, HashSet<string> removed)
    {
        var result = new List<BranchSelection>();
        foreach (var edge in edges)
        {
            if (edge.ParentId is not null && removed.Contains(edge.ParentId)) continue;
            if (!removed.Contains(edge.ChildId)) { result.Add(edge); continue; }
            var old = rows.Single(row => row.Id == edge.ChildId);
            var siblings = rows.Where(row => row.ParentRunId == old.ParentRunId).OrderBy(row => row.StartedAt)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
            int index = Array.FindIndex(siblings, row => row.Id == old.Id);
            var replacement = siblings.Skip(index + 1).FirstOrDefault(row => !removed.Contains(row.Id)) ??
                siblings.Take(index).LastOrDefault(row => !removed.Contains(row.Id));
            if (replacement is not null) result.Add(new(edge.ParentId, replacement.Id));
        }
        return result;
    }
    private void SelectRunAncestry(SqliteTransaction transaction, IReadOnlyList<StoredRun> rows, string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (!seen.Add(id)) throw new InvalidDataException("Run ancestry is cyclic.");
            var run = rows.Single(value => value.Id == id);
            WriteSelection(transaction, "run_selections", run.ConversationId, new(run.ParentRunId, run.Id));
            if (run.ParentRunId is null) return;
            id = run.ParentRunId;
        }
    }
}
