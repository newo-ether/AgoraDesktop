using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public Task<StoredConversation> ForkConversationAsync(string conversationId, string? throughMessageId = null,
        CancellationToken token = default, string? expectedRevision = null) => Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            var source = Store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
            CheckRevision(source, expectedRevision);
            var path = SelectedMessages(source).ToArray();
            if (throughMessageId is not null)
            {
                int index = Array.FindIndex(path, row => row.Id == throughMessageId && !ProtocolRow(row));
                if (index < 0) throw new InvalidOperationException("Fork target is no longer selected.");
                path = path[..(index + 1)];
            }
            if (path.Length == 0) throw new InvalidOperationException("Conversation has no completed Run.");
            var runs = new Dictionary<string, StoredRun>(StringComparer.Ordinal);
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            void IncludeRun(string id)
            {
                if (runs.ContainsKey(id)) return;
                if (!visiting.Add(id)) throw new InvalidDataException("Run ancestry is cyclic.");
                var run = source.Runs.SingleOrDefault(value => value.Id == id) ?? throw new InvalidDataException("Run is missing.");
                if (run.IsLive) throw new InvalidOperationException("Wait for generation to finish before forking.");
                if (run.ParentRunId is { } parent) IncludeRun(parent);
                visiting.Remove(id); runs.Add(id, run);
            }
            foreach (var row in path) IncludeRun(row.RunId);
            var messages = path.ToDictionary(row => row.Id, StringComparer.Ordinal);
            var pending = new Queue<string>(messages.Keys);
            while (pending.TryDequeue(out var parent))
                foreach (var row in source.Messages.Where(row => row.ParentId == parent && runs.ContainsKey(row.RunId) && ProtocolRow(row)))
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
                selected.Skip(path.Length).Any(row => !ProtocolRow(row) || row.RunId != runIds[path[^1].RunId]))
                throw new InvalidDataException("Fork validation found a truncated selected path.");
            return Store.CreateForkGraphWithMedia(source, fork, Path.Combine(Paths.Root, "media"), token);
        }, token);

    private static string ForkMessageId(string source) => new[] { "tool_", "result_", "compact_" }
        .FirstOrDefault(prefix => source.StartsWith(prefix, StringComparison.Ordinal)) + Guid.NewGuid().ToString("N");
    private static bool ProtocolRow(StoredMessage row) => row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
        row.Id.StartsWith("result_", StringComparison.Ordinal) || row.Role == StoredMessageRole.User &&
        row.Payload.Element.TryGetProperty("segments", out var segments) && segments.EnumerateArray().Any(segment => segment.TryGetProperty("toolResult", out _));
}
