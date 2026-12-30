using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using static Agora.Storage.BranchMutations;
using static Agora.Storage.BranchRules;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.MediaPaths;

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

internal sealed class BranchTransactions(
    ConversationWriter session,
    ConversationDeletion deletion,
    MediaRetention retention,
    SyncMetadataRows metadata)
{
    internal bool SelectMessageBranch(string conversationId, StoredMessage expected, string childId,
        IReadOnlyList<BranchSelection> expectedSelections, long at)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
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
            session.CommitChange(transaction, conversationId);
            return true;
        }
    }

    internal bool DeleteMessageBranch(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> expectedSelections, long at, BranchRemovalConfirmation? confirmation = null)
    {
        if (expected.ConversationId != conversationId)
            throw new InvalidOperationException("Deletion target belongs to another conversation.");
        if (expected.Id.StartsWith("compact_", StringComparison.Ordinal))
            throw new ArgumentException("Compact deletion has target-only semantics.", nameof(expected));
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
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
            bool shared = metadata.RecordBranchRemoval(transaction, conversationId, removed, removed.Count == messages.Count);
            if (removed.Count == messages.Count && !shared) return deletion.DeleteConversationTree(transaction, conversationId);
            var media = new HashSet<string>(MediaComparer);
            RemoveBranches(transaction, conversationId, messages, runs, removed, expected.ParentId, at, media);
            session.CommitChange(transaction, conversationId);
            retention.ReclaimMedia(media);
            return true;
        }
    }

    internal StoredConversation CreateForkGraphWithMedia(DurableGraphSnapshot expected, DurableGraphSnapshot fork,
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

    internal void CreateForkGraph(DurableGraphSnapshot expected, DurableGraphSnapshot fork)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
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
            session.CommitChange(transaction, fork.Conversation.Id);
        }
    }
}
