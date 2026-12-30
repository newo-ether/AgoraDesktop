using static Agora.Storage.BranchRules;
using System.Text.Json.Nodes;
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
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, conversationId), expectedSelections))
                throw new InvalidOperationException("Branch target changed or the conversation is busy.");
            var child = ReadMessage(transaction, conversationId, childId);
            if (child is null || child.ParentId != expected.ParentId || child.Role != expected.Role ||
                expected.ConversationId != conversationId ||
                child.Id.StartsWith("tool_", StringComparison.Ordinal) || expected.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                child.Id.StartsWith("result_", StringComparison.Ordinal) || expected.Id.StartsWith("result_", StringComparison.Ordinal) ||
                child.Role == StoredMessageRole.User && (HasToolSegments(child) || HasToolSegments(expected)) ||
                child.Id.StartsWith("compact_", StringComparison.Ordinal) || expected.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Branch selection requires an ordinary sibling.", nameof(childId));
            WriteSelection(transaction, SelectionKind.Message, conversationId, new(child.ParentId, child.Id));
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
                runs.Any(run => run.IsLive) || !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, conversationId), expectedSelections))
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
        var emptyRuns = FindEmptyRuns(messages, runs, removed);
        var repaired = RepairMessageSelections(ReadSelections(transaction, SelectionKind.Message, conversationId), messages, removed);
        Execute(transaction, "DELETE FROM message_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in repaired) WriteSelection(transaction, SelectionKind.Message, conversationId, edge);
        var runEdges = RepairRunSelections(ReadSelections(transaction, SelectionKind.Run, conversationId), runs, emptyRuns);
        Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in runEdges) WriteSelection(transaction, SelectionKind.Run, conversationId, edge);
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        foreach (var id in removed) Execute(transaction, "DELETE FROM messages WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        EraseStaleSyncDetails(transaction, conversationId);
        foreach (var id in emptyRuns) Execute(transaction, "DELETE FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        var survivingRuns = runs.Where(run => !emptyRuns.Contains(run.Id)).ToArray();
        var replacement = repaired.SingleOrDefault(edge => edge.ParentId == parentId)?.ChildId;
        if (replacement is not null) SelectRunAncestry(transaction, survivingRuns, messages.Single(row => row.Id == replacement).RunId);
        TouchTree(transaction, conversationId, at, true);
    }

    private void SelectRunAncestry(SqliteTransaction transaction, IReadOnlyList<StoredRun> rows, string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (!seen.Add(id)) throw new InvalidDataException("Run ancestry is cyclic.");
            var run = rows.Single(value => value.Id == id);
            WriteSelection(transaction, SelectionKind.Run, run.ConversationId, new(run.ParentRunId, run.Id));
            if (run.ParentRunId is null) return;
            id = run.ParentRunId;
        }
    }

    public StoredConversation CreateForkGraphWithMedia(DurableGraphSnapshot expected, DurableGraphSnapshot fork,
        string mediaRoot, CancellationToken token = default)
    {
        using var media = new NativeArchiveMedia(mediaRoot, token);
        JsonObjectPayload Rewrite(JsonObjectPayload payload) => new(media.Rewrite(JsonNode.Parse(payload.Json)!.AsObject()).ToJsonString());
        var conversation = fork.Conversation;
        var clonedConversation = new StoredConversation(conversation.Id, conversation.Title, conversation.ModelId,
            conversation.LastUpdated, conversation.DataChangedAt, conversation.HasUnreadGeneration, Rewrite(conversation.Payload));
        var messages = fork.Messages.Select(row => new StoredMessage(row.Id, row.ConversationId, row.ParentId, row.RunId,
            row.RunSequence, row.Role, row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass, Rewrite(row.Payload))).ToArray();
        token.ThrowIfCancellationRequested();
        CreateForkGraph(expected, new DurableGraphSnapshot(clonedConversation, fork.Runs, messages, fork.MessageSelections, fork.RunSelections));
        media.Publish();
        return clonedConversation;
    }

    public void CreateForkGraph(DurableGraphSnapshot expected, DurableGraphSnapshot fork)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            string source = expected.Conversation.Id;
            if (ReadConversation(transaction, source) != expected.Conversation ||
                !ReadMessages(transaction, source).ToHashSet().SetEquals(expected.Messages) ||
                !ReadRuns(transaction, source).ToHashSet().SetEquals(expected.Runs) ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, source), expected.MessageSelections) ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Run, source), expected.RunSelections) ||
                expected.Runs.Any(run => run.IsLive))
                throw new InvalidOperationException("Fork source changed or is generating.");
            if (fork.Conversation.Id == source || fork.Runs.Any(run => run.ConversationId != fork.Conversation.Id || run.IsLive) ||
                fork.Messages.Any(row => row.ConversationId != fork.Conversation.Id))
                throw new ArgumentException("Fork graph must have fresh terminal ownership.", nameof(fork));
            InsertConversation(transaction, fork.Conversation);
            foreach (var run in fork.Runs) InsertRun(transaction, run);
            foreach (var row in fork.Messages) InsertMessage(transaction, row);
            foreach (var edge in fork.MessageSelections) WriteSelection(transaction, SelectionKind.Message, fork.Conversation.Id, edge);
            foreach (var edge in fork.RunSelections) WriteSelection(transaction, SelectionKind.Run, fork.Conversation.Id, edge);
            ValidateNativeGraph(transaction);
            CommitChange(transaction, fork.Conversation.Id);
        }
    }
}
