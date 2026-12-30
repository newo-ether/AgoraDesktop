using System.Text.Json;
using Agora.Storage;
using static Agora.Execution.ChatPath;
using static Agora.Execution.DesktopRuntime;

namespace Agora.Execution;

internal sealed record BranchDeletion(StoredMessage Target, IReadOnlyList<BranchSelection> Selections,
    BranchRemovalConfirmation? Confirmation)
{
    // Before stopping agents, reject a stale share even if the visible rows
    // stayed identical. The transaction still checks the root at commit time.
    public void CheckScope(SqliteConversationStore store)
    {
        if (Confirmation == null) return;
        var pair = store.NewChatSync.Pair;
        string? root = pair == null ? null : store.ActiveSyncRoot(pair, Target.ConversationId);
        if (root != Confirmation.Root || root != null && pair != Confirmation.Pair)
            throw new SyncScopeChangedException();
    }

    public bool Commit(SqliteConversationStore store) => store.DeleteMessageBranch(Target.ConversationId,
        Target, Selections, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Confirmation);
}

// Branch writes always enter through the existing conversation mailbox. Fork
// snapshots and replacements are validated inside the same idle mutation.
public sealed class BranchCommands
{
    private readonly RuntimeHost host;
    private readonly SqliteConversationStore store;
    private readonly string root;
    private readonly ChatAdmission admission;
    private readonly Func<ConversationTreeDeletion> treeDeletion;
    private readonly Func<string, bool> activeLoop;

    internal BranchCommands(RuntimeHost host, SqliteConversationStore store, string root, ChatAdmission admission,
        Func<ConversationTreeDeletion> treeDeletion, Func<string, bool> activeLoop)
    {
        this.host = host;
        this.store = store;
        this.root = root;
        this.admission = admission;
        this.treeDeletion = treeDeletion;
        this.activeLoop = activeLoop;
    }

    public Task<StoredConversation> ForkAsync(string conversationId, string? throughMessageId = null,
        CancellationToken token = default, string? expectedRevision = null) =>
        host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            var source = store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
            CheckRevision(source, expectedRevision);
            var fork = ConversationFork.Build(source, throughMessageId);
            return store.CreateForkGraphWithMedia(source, fork, Path.Combine(root, "media"), token);
        }, token);

    public Task<bool> SelectAsync(string conversationId, StoredMessage expected, string siblingId,
        IReadOnlyList<BranchSelection> selections, CancellationToken token = default, string? expectedRevision = null) =>
        host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (expectedRevision != null) CheckRevision(store.ReadSnapshot(conversationId), expectedRevision);
            return store.SelectMessageBranch(conversationId, expected, siblingId, selections, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }, token);

    public async Task<bool> DeleteAsync(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> selections, CancellationToken token = default, string? expectedRevision = null,
        BranchRemovalConfirmation? confirmation = null)
    {
        if (expected.ConversationId != conversationId)
            throw new InvalidOperationException("Deletion target belongs to another conversation.");
        var session = host.OpenConversation(conversationId);
        StoredConversation? root = null;
        var deletion = new BranchDeletion(expected, selections, confirmation);
        bool removed = await session.MutateIdleGraphAsync(() =>
        {
            var graph = store.ReadSnapshot(conversationId);
            CheckRevision(graph, expectedRevision);
            if (confirmation != null && graph != null) confirmation.Verify(conversationId, graph.Messages, graph.Runs);
            if (graph is null || !BranchDeletesConversation(graph, expected.Id)) return deletion.Commit(store);
            if (expectedRevision != null) throw new InvalidOperationException("A message action cannot delete a conversation.");
            if (activeLoop(conversationId))
                throw new InvalidOperationException("Stop the conversation Loop before deleting this chat.");
            if (!graph.Messages.Contains(expected) || !graph.MessageSelections.ToHashSet().SetEquals(selections))
                throw new InvalidOperationException("Deletion target changed.");
            root = graph.Conversation;
            return false;
        }, token).ConfigureAwait(false);
        if (root is null) return removed;
        token.ThrowIfCancellationRequested();
        await treeDeletion().DeleteTreeAsync(root, deletion).ConfigureAwait(false);
        return true;
    }

    public async Task<BranchReplacement?> ReplaceAsync(DurableGraphSnapshot displayed, StoredMessage source,
        string? editedText, OpenAiChatConfiguration configuration)
    {
        var revision = GraphRevision(displayed);
        var run = editedText is null
            ? await RegenerateAsync(displayed.Conversation.Id, source, configuration, expectedRevision: revision).ConfigureAwait(false)
            : await EditAsync(displayed.Conversation.Id, source, editedText, configuration, expectedRevision: revision).ConfigureAwait(false);
        return run is null ? null : new BranchReplacement(source, run);
    }

    internal Task<ExecutionRun?> EditAsync(string conversationId, StoredMessage expected, string text,
        OpenAiChatConfiguration configuration, CancellationToken token = default, string? expectedRevision = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var session = host.OpenConversation(conversationId);
        return session.MutateIdleGraphAsync(() =>
        {
            var path = RequireActionTarget(conversationId, expected);
            var graph = path.Graph;
            CheckRevision(graph, expectedRevision);
            if (expected.Role != StoredMessageRole.User || !IsNormalMessage(expected) || expected.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Only an ordinary user message can be edited.");
            var parent = expected.ParentId is null ? null : graph.Messages.Single(row => row.Id == expected.ParentId);
            var request = new DirectSendRequest(conversationId, new JsonObjectPayload(JsonSerializer.Serialize(new { text })),
                configuration.Model, parent?.Id, parent?.RunId, conversationModelId: configuration.Model,
                expectedSelections: graph.MessageSelections);
            return session.StartGraphGeneration(admission.PrepareBranchInput(request, configuration), token);
        }, token);
    }

    internal Task<ExecutionRun?> RegenerateAsync(string conversationId, StoredMessage expected,
        OpenAiChatConfiguration configuration, CancellationToken token = default, string? expectedRevision = null)
    {
        var session = host.OpenConversation(conversationId);
        return session.MutateIdleGraphAsync(() =>
        {
            var path = RequireActionTarget(conversationId, expected);
            var graph = path.Graph;
            CheckRevision(graph, expectedRevision);
            var selected = path.Visible;
            int index = 0;
            while (index < selected.Count && selected[index].Id != expected.Id) index++;
            if (index == selected.Count || expected.Role != StoredMessageRole.Model || (!IsNormalMessage(expected) && !HasRoundReferences(expected)) || expected.Id.StartsWith("compact_", StringComparison.Ordinal) ||
                selected.Skip(index + 1).TakeWhile(row => row.RunId == expected.RunId).Any(row => row.Role == StoredMessageRole.Model))
                throw new ArgumentException("Regenerate requires the terminal ordinary assistant of one generation.");
            var first = selected.Take(index + 1).Reverse().TakeWhile(row => row.RunId == expected.RunId).Last();
            var input = selected.Take(index + 1).LastOrDefault(row => row.RunId == expected.RunId && row.Role == StoredMessageRole.User && IsNormalMessage(row));
            var parentId = input?.Id ?? first.ParentId ?? throw new InvalidOperationException("Generation input is missing.");
            var parent = graph.Messages.Single(row => row.Id == parentId);
            var request = new DirectSendRequest(conversationId, JsonObjectPayload.Empty, configuration.Model, parent.Id, parent.RunId,
                expectedSelections: graph.MessageSelections, persistInput: false);
            return session.StartGraphGeneration(admission.PrepareBranchInput(request, configuration), token);
        }, token);
    }

    private ChatPath RequireActionTarget(string conversation, StoredMessage expected)
    {
        var graph = store.ReadSnapshot(conversation) ?? throw new InvalidOperationException("Conversation is missing.");
        var path = new ChatPath(graph);
        if (expected.ConversationId != conversation || graph.Messages.SingleOrDefault(row => row.Id == expected.Id) != expected ||
            !path.Selected.Any(row => row.Id == expected.Id) || graph.Runs.Any(run => run.IsLive))
            throw new InvalidOperationException("Message changed, is not selected, or the conversation is busy.");
        return path;
    }
}
