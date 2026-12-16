using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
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
                !SelectionsEqual(ReadSelections(transaction, "message_selections", source), expected.MessageSelections) ||
                !SelectionsEqual(ReadSelections(transaction, "run_selections", source), expected.RunSelections) ||
                ReadRuns(transaction, source).Any(run => run.IsLive))
                throw new InvalidOperationException("Fork source changed or is generating.");
            if (fork.Conversation.Id == source || fork.Runs.Any(run => run.ConversationId != fork.Conversation.Id || run.IsLive) ||
                fork.Messages.Any(row => row.ConversationId != fork.Conversation.Id))
                throw new ArgumentException("Fork graph must have fresh terminal ownership.", nameof(fork));
            InsertConversation(transaction, fork.Conversation);
            foreach (var run in fork.Runs) InsertRun(transaction, run);
            foreach (var row in fork.Messages) InsertMessage(transaction, row);
            foreach (var edge in fork.MessageSelections) WriteSelection(transaction, "message_selections", fork.Conversation.Id, edge);
            foreach (var edge in fork.RunSelections) WriteSelection(transaction, "run_selections", fork.Conversation.Id, edge);
            ValidateNativeGraph(transaction);
            CommitChange(transaction, fork.Conversation.Id);
        }
    }
}
