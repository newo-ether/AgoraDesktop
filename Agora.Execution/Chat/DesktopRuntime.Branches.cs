using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // Version the selected graph, not the page a particular reader has loaded.
    // A branch command must not affect descendants added after its confirmation.
    internal static string GraphRevision(DurableGraphSnapshot graph)
    {
        var chat = graph.Conversation;
        // A parent's automatic acknowledgement advances the child storage clock even
        // after an idle page was published. Version the child's actual content instead.
        JsonObject? agent = null;
        if (SqliteConversationStore.AgentParent(chat) != null)
        {
            agent = JsonNode.Parse(chat.Payload.Json)!.AsObject();
            agent.Remove("subagentDeliveredResultId");
        }
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            chat.Id, chat.ModelId, chat.Title, chat.LastUpdated, agent,
            changed = agent == null ? chat.DataChangedAt : (long?)null,
            messages = graph.Messages.Select(m => new
            {
                m.Id, m.ParentId, m.RunId, m.RunSequence, m.Role, m.Status, m.Timestamp, m.ModelName,
                body = agent == null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(m.Payload.Json))
            }),
            graph.MessageSelections, graph.RunSelections
        })));
    }

    private static void CheckRevision(DurableGraphSnapshot? graph, string? revision)
    {
        if (revision != null && (graph == null || graph.Runs.Any(run => run.IsLive) || GraphRevision(graph) != revision))
            throw new InvalidOperationException("The conversation changed.");
    }

    public static IReadOnlyList<StoredMessage> MessageBranches(DurableGraphSnapshot graph, StoredMessage target) =>
        graph.Messages.Where(row => row.ParentId == target.ParentId && row.Role == target.Role &&
            IsVisibleMessage(row) && (row.Role == StoredMessageRole.Model || IsNormalMessage(row)) &&
            !row.Id.StartsWith("compact_", StringComparison.Ordinal))
            .OrderBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

    public static StoredMessage? MessageActionAnchor(DurableGraphSnapshot graph, StoredMessage target) =>
        MessageActionAnchor(SelectedMessages(graph).Where(IsVisibleMessage).ToArray(), target);

    internal static StoredMessage? MessageActionAnchor(IReadOnlyList<StoredMessage> selected, StoredMessage target)
    {
        if (target.Id.StartsWith("compact_", StringComparison.Ordinal) || !IsVisibleMessage(target) ||
            (!IsNormalMessage(target) && !HasRoundReferences(target))) return null;
        if (target.Role == StoredMessageRole.User) return target;
        int index = 0;
        while (index < selected.Count && selected[index].Id != target.Id) index++;
        if (index >= selected.Count || selected.Skip(index + 1).TakeWhile(row => row.RunId == target.RunId)
            .Any(row => row.Role == StoredMessageRole.Model && (IsNormalMessage(row) || HasRoundReferences(row)))) return null;
        return selected.Take(index + 1).Reverse().TakeWhile(row => row.RunId == target.RunId)
            .Where(row => row.Role == StoredMessageRole.Model).LastOrDefault();
    }

    public Task<bool> SelectBranchAsync(string conversationId, StoredMessage expected, string siblingId,
        IReadOnlyList<BranchSelection> selections, CancellationToken token = default, string? expectedRevision = null) =>
        Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (expectedRevision != null) CheckRevision(Store.ReadSnapshot(conversationId), expectedRevision);
            return Store.SelectMessageBranch(conversationId, expected, siblingId, selections, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }, token);

    public async Task<bool> DeleteBranchAsync(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> selections, CancellationToken token = default, string? expectedRevision = null)
    {
        var session = Host.OpenConversation(conversationId);
        StoredConversation? root = null;
        bool Commit() => Store.DeleteMessageBranch(conversationId, expected, selections, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        bool removed = await session.MutateIdleGraphAsync(() =>
        {
            var graph = Store.ReadSnapshot(conversationId);
            CheckRevision(graph, expectedRevision);
            if (graph is null || !BranchDeletesConversation(graph, expected.Id)) return Commit();
            if (expectedRevision != null) throw new InvalidOperationException("A message action cannot delete a conversation.");
            if (Automation.Loops.Any(loop => loop.ConversationId == conversationId && loop.Active))
                throw new InvalidOperationException("Stop the conversation Loop before deleting this chat.");
            if (!graph.Messages.Contains(expected) || !graph.MessageSelections.ToHashSet().SetEquals(selections))
                throw new InvalidOperationException("Deletion target changed.");
            root = graph.Conversation;
            return false;
        }, token).ConfigureAwait(false);
        if (root is null) return removed;
        token.ThrowIfCancellationRequested();
        await DeleteTreeAsync(root, Commit).ConfigureAwait(false);
        return true;
    }

    public static bool BranchDeletesConversation(DurableGraphSnapshot graph, string rootId)
    {
        if (graph.Messages.All(row => row.Id != rootId)) return false;
        var children = graph.Messages.ToLookup(row => row.ParentId);
        var removed = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var pending = new Queue<string>(); pending.Enqueue(rootId);
        while (pending.TryDequeue(out var parent))
            foreach (var row in children[parent])
                if (removed.Add(row.Id)) pending.Enqueue(row.Id);
        return removed.Count == graph.Messages.Count;
    }

    public async Task<BranchReplacement?> ReplaceBranchAsync(DurableGraphSnapshot displayed, StoredMessage source,
        string? editedText, OpenAiChatConfiguration configuration)
    {
        var revision = GraphRevision(displayed);
        var run = editedText is null
            ? await RegenerateAsync(displayed.Conversation.Id, source, configuration, expectedRevision: revision).ConfigureAwait(false)
            : await EditMessageAsync(displayed.Conversation.Id, source, editedText, configuration, expectedRevision: revision).ConfigureAwait(false);
        return run is null ? null : new BranchReplacement(source, run);
    }

    public Task<ExecutionRun?> EditMessageAsync(string conversationId, StoredMessage expected, string text,
        OpenAiChatConfiguration configuration, CancellationToken token = default, string? expectedRevision = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var session = Host.OpenConversation(conversationId);
        return session.MutateIdleGraphAsync(() =>
        {
            var graph = RequireActionTarget(conversationId, expected);
            CheckRevision(graph, expectedRevision);
            if (expected.Role != StoredMessageRole.User || !IsNormalMessage(expected) || expected.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Only an ordinary user message can be edited.");
            var parent = expected.ParentId is null ? null : graph.Messages.Single(row => row.Id == expected.ParentId);
            var request = new DirectSendRequest(conversationId, new JsonObjectPayload(JsonSerializer.Serialize(new { text })),
                configuration.Model, parent?.Id, parent?.RunId, conversationModelId: configuration.Model,
                expectedSelections: graph.MessageSelections);
            return session.StartGraphGeneration(generation.Prepare(request, ResolveInstructions(configuration, conversationId), Tools(conversationId, configuration)), token);
        }, token);
    }

    public Task<ExecutionRun?> RegenerateAsync(string conversationId, StoredMessage expected,
        OpenAiChatConfiguration configuration, CancellationToken token = default, string? expectedRevision = null)
    {
        var session = Host.OpenConversation(conversationId);
        return session.MutateIdleGraphAsync(() =>
        {
            var graph = RequireActionTarget(conversationId, expected);
            CheckRevision(graph, expectedRevision);
            var selected = SelectedMessages(graph).Where(IsVisibleMessage).ToArray();
            int index = selected.ToList().FindIndex(row => row.Id == expected.Id);
            if (expected.Role != StoredMessageRole.Model || (!IsNormalMessage(expected) && !HasRoundReferences(expected)) || expected.Id.StartsWith("compact_", StringComparison.Ordinal) ||
                selected.Skip(index + 1).TakeWhile(row => row.RunId == expected.RunId).Any(row => row.Role == StoredMessageRole.Model))
                throw new ArgumentException("Regenerate requires the terminal ordinary assistant of one generation.");
            var first = selected.Take(index + 1).Reverse().TakeWhile(row => row.RunId == expected.RunId).Last();
            var input = selected.Take(index + 1).LastOrDefault(row => row.RunId == expected.RunId && row.Role == StoredMessageRole.User && IsNormalMessage(row));
            var parentId = input?.Id ?? first.ParentId ?? throw new InvalidOperationException("Generation input is missing.");
            var parent = graph.Messages.Single(row => row.Id == parentId);
            var request = new DirectSendRequest(conversationId, JsonObjectPayload.Empty, configuration.Model, parent.Id, parent.RunId,
                expectedSelections: graph.MessageSelections, persistInput: false);
            return session.StartGraphGeneration(generation.Prepare(request, ResolveInstructions(configuration, conversationId), Tools(conversationId, configuration)), token);
        }, token);
    }

    private DurableGraphSnapshot RequireActionTarget(string conversation, StoredMessage expected)
    {
        var graph = Store.ReadSnapshot(conversation) ?? throw new InvalidOperationException("Conversation is missing.");
        if (expected.ConversationId != conversation || graph.Messages.SingleOrDefault(row => row.Id == expected.Id) != expected ||
            !SelectedMessages(graph).Any(row => row.Id == expected.Id) || graph.Runs.Any(run => run.IsLive))
            throw new InvalidOperationException("Message changed, is not selected, or the conversation is busy.");
        return graph;
    }
}
