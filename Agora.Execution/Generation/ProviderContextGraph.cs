using Agora.Storage;
using static Agora.Execution.ProviderHistory;

namespace Agora.Execution;

// One immutable input graph per request. No state survives the next compile or retry.
internal sealed class ProviderContextGraph
{
    private readonly DurableGraphSnapshot graph;
    internal IReadOnlyList<StoredMessage> Path { get; }
    private ILookup<string?, StoredMessage> ProtocolChildren { get; }
    internal ILookup<string?, StoredMessage> ResultsByParent { get; }

    internal ProviderContextGraph(DurableGraphSnapshot graph, string parentMessageId)
    {
        this.graph = graph;
        var rows = graph.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var path = new List<StoredMessage>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? next = parentMessageId;
        while (next is not null)
        {
            if (!visited.Add(next) || !rows.TryGetValue(next, out var row) || row.ConversationId != graph.Conversation.Id)
                throw new InvalidDataException("Provider context has a missing, foreign or cyclic parent.");
            path.Add(row);
            if (IsCompact(row) && row.Status == StoredMessageStatus.Success) break;
            next = row.ParentId;
        }
        path.Reverse();
        Path = path;
        ProtocolChildren = graph.Messages
            .Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal) || m.Id.StartsWith("result_", StringComparison.Ordinal))
            .ToLookup(m => m.ParentId);
        ResultsByParent = graph.Messages.Where(m => m.Id.StartsWith("result_", StringComparison.Ordinal) ||
            (m.Role == StoredMessageRole.User && !IsSyncedHistory(m) && ToolSegments(m.Payload.Element).Any()))
            .ToLookup(m => m.ParentId);
    }

    internal SavedImageDescriptions? RestoreDescriptions(OpenAiChatConfiguration configuration, bool accountPendingTools)
    {
        SavedImageDescriptions? descriptions = configuration.PassTranscription;
        if (descriptions is null && accountPendingTools && configuration.Transcription != null)
            descriptions = new SavedImageDescriptions();
        if (descriptions is not null)
        {
            var restoreRows = new List<StoredMessage>(Path);
            var seenRestore = Path.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            void CollectProtocol(string parentId, string runId)
            {
                foreach (var child in ProtocolChildren[parentId].Where(c => c.RunId == runId)
                    .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal))
                {
                    if (!seenRestore.Add(child.Id)) continue;
                    restoreRows.Add(child);
                    CollectProtocol(child.Id, runId);
                }
            }
            foreach (var row in Path)
                if (!row.Id.StartsWith("tool_", StringComparison.Ordinal) && !row.Id.StartsWith("result_", StringComparison.Ordinal))
                    CollectProtocol(row.Id, row.RunId);
            descriptions.Restore(restoreRows);
        }
        return descriptions;
    }

    internal HashSet<string> NativeCallIds()
    {
        var runs = Path.Select(m => m.RunId).ToHashSet(StringComparer.Ordinal);
        return graph.Messages.Where(m => m.Role == StoredMessageRole.Model && runs.Contains(m.RunId) &&
                !IsSyncedHistory(m))
            .SelectMany(m => ToolSegments(m.Payload.Element))
            .Select(t => Text(t, "toolCallId")).ToHashSet(StringComparer.Ordinal);
    }

    internal async Task VisitAsync(bool accountPendingTools, Func<StoredMessage, bool, bool, Task> emit)
    {
        async Task EmitProtocolSubtreeAsync(StoredMessage node, string runId, bool afterCompact)
        {
            if (node.RunId != runId) return;
            await emit(node, false, afterCompact).ConfigureAwait(false);
            foreach (var child in ProtocolChildren[node.Id].Where(c => c.RunId == runId)
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal))
                await EmitProtocolSubtreeAsync(child, runId, afterCompact).ConfigureAwait(false);
        }
        for (int i = 0; i < Path.Count; i++)
        {
            var row = Path[i];
            bool afterCompact = i > 0;
            bool isProtocol = row.Id.StartsWith("tool_", StringComparison.Ordinal) || row.Id.StartsWith("result_", StringComparison.Ordinal);
            if (isProtocol)
            {
                await emit(row, false, afterCompact).ConfigureAwait(false);
                continue;
            }
            if (i + 1 < Path.Count && Path[i + 1].RunId == row.RunId &&
                (Path[i + 1].Id.StartsWith("tool_", StringComparison.Ordinal) || Path[i + 1].Id.StartsWith("result_", StringComparison.Ordinal)))
            {
                // Only the model checkpoint is redundant. Imported inline trees
                // may attach the first protocol request directly to the question.
                if (row.Role == StoredMessageRole.User)
                    await emit(row, false, afterCompact).ConfigureAwait(false);
                continue;
            }
            var toolRoots = ProtocolChildren[row.Id]
                .Where(c => c.RunId == row.RunId && c.Id.StartsWith("tool_", StringComparison.Ordinal))
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            foreach (var root in toolRoots)
                await EmitProtocolSubtreeAsync(root, row.RunId, afterCompact).ConfigureAwait(false);
            if (toolRoots.Length > 0 && IsInFlight(row.Status))
            {
                if (accountPendingTools)
                    await emit(row, true, afterCompact).ConfigureAwait(false);
                continue;
            }
            await emit(row, toolRoots.Length > 0, afterCompact).ConfigureAwait(false);
        }
    }

    private static bool IsInFlight(StoredMessageStatus status) => status is StoredMessageStatus.Sending or
        StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
}
