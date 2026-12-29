using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public async Task<ExecutionRun?> CompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount = DesktopContextOptions.DefaultRetainCount, string compactPrompt = CompactDefaults.Prompt,
        bool preserveSystemPrompt = true, CancellationToken token = default, StoredMessage? expectedReplacement = null,
        bool automatic = false)
    {
        var prepared = await PrepareCompactAsync(conversationId, configuration, retainCount, compactPrompt,
            preserveSystemPrompt, token, expectedReplacement, automatic).ConfigureAwait(false);
        return prepared is null ? null : await Host.OpenConversation(conversationId)
            .SendAsync(prepared.Request, prepared.Worker, token).ConfigureAwait(false);
    }

    private async Task<PreparedGuidance?> PrepareCompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount, string compactPrompt, bool preserveSystemPrompt, CancellationToken token,
        StoredMessage? expectedReplacement = null, bool automatic = false, string? boundaryMessageId = null, bool allowLiveRun = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainCount);
        ArgumentException.ThrowIfNullOrWhiteSpace(compactPrompt);
        var graph = Store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("There is no conversation to compact.");
        if (!allowLiveRun && graph.Runs.Any(run => run.IsLive)) return null;
        // A retry replaces the run in place. Never upgrade a stale menu's ID
        // to the new run between choosing the row and preflighting this request.
        var target = expectedReplacement;
        if (target != null)
        {
            if (!target.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Recompact requires a Compact target.", nameof(expectedReplacement));
            if (target.ConversationId != conversationId || !SelectedMessages(graph).Contains(target))
                throw new InvalidOperationException("Compact target changed.");
        }
        var boundary = boundaryMessageId is not null ? graph.Messages.Single(m => m.Id == boundaryMessageId) :
            target?.ParentId is { } parent ? graph.Messages.Single(m => m.Id == parent) : SelectedMessages(graph).LastOrDefault();
        if (boundary is null) return null;
        var selected = Ancestors(graph, boundary.Id);
        int nearest = selected.FindLastIndex(message => message.Id.StartsWith("compact_", StringComparison.Ordinal) &&
            message.Status == StoredMessageStatus.Success);
        // Compose keeps physical messages, including each tool result. Never split a tool
        // request from its results when the requested retention boundary falls inside a round.
        var active = ExpandToolResults(graph, selected.Skip(nearest + 1)
            .Where(m => !m.Id.StartsWith("compact_", StringComparison.Ordinal)))
            .Where(m => !IsNormalMessage(m) || !string.IsNullOrWhiteSpace(MessageText(m)) ||
                m.Payload.Element.TryGetProperty("images", out var images) && images is { ValueKind: JsonValueKind.Array } &&
                images.GetArrayLength() > 0).ToArray();
        int cut = Math.Max(0, active.Length - retainCount);
        while (cut > 0 && cut < active.Length && active[cut].Role == StoredMessageRole.User &&
               !IsNormalMessage(active[cut]) && active[cut - 1].RunId == active[cut].RunId &&
               !IsNormalMessage(active[cut - 1])) cut--;
        // Only automatic compaction requires a non-empty prefix. Manual compaction sends
        // the selected context even if all recent rows will be copied into the result.
        if (automatic && cut == 0) return null;
        var retainedText = RetainedText(active.Skip(cut));
        var resolved = ResolveInstructions(configuration, conversationId);
        var output = resolved.ForCompact(compactPrompt, preserveSystemPrompt,
            (text, success) => CompactText(text, success, retainedText));
        var id = target?.Id ?? "compact_" + Guid.NewGuid().ToString("N");
        var request = new DirectSendRequest(conversationId, JsonObjectPayload.Empty, configuration.Model, boundary.Id,
            boundary.RunId, expectedSelections: graph.MessageSelections, outputMessageId: id,
            persistInput: false, touchConversation: !automatic, replaceOutput: target);
        output.CompactPlanJson = CompactPlanProjection.Capture(ReadPlan(graph.Conversation));
        // Preserve the same tool definitions for a same-model compact. Execution remains prohibited
        // by ToolsDisabled, including when a provider ignores the summary instruction.
        var definitions = preserveSystemPrompt && graph.Conversation.ModelId == configuration.Model
            ? Tools(conversationId, configuration) : null;
        output.CompactInputLimit = CompactInputCapacity(output);
        if (output.CompactInputLimit != null)
        {
            // Check the whole selected path before replacing an existing summary. This pass
            // uses bounded media headers and never invokes image transcription.
            var messages = await OpenAiChatContext.CompileMessagesAsync(graph, boundary.Id, output, token,
                accountPendingTools: true).ConfigureAwait(false);
            output.CheckCompactCapacity(JsonSerializer.SerializeToElement(new { messages }),
                definitions?.PricingDefinitions(output));
        }
        return generation.Prepare(request, output, definitions);
    }

    public Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null) =>
        Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            // Recompact retains the ID but replaces the run. The exact row
            // selected by the caller must survive the wait for this mailbox.
            if (expected != null && expected.Id != messageId) throw new InvalidOperationException("Compact target changed.");
            var target = expected ?? Store.ReadSnapshot(conversationId)?.Messages.SingleOrDefault(m => m.Id == messageId);
            return target is not null && Store.DeleteCompact(conversationId, target, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }, token);

    private static List<StoredMessage> Ancestors(DurableGraphSnapshot graph, string id)
    {
        var rows = graph.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var result = new List<StoredMessage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = id;
        while (next is not null)
        {
            if (!seen.Add(next) || !rows.TryGetValue(next, out var row)) throw new InvalidDataException("Context ancestry is invalid.");
            result.Add(row);
            next = row.ParentId;
        }
        result.Reverse();
        return result;
    }

    internal static bool IsNormalMessage(StoredMessage message) => !message.Id.StartsWith("compact_", StringComparison.Ordinal) &&
        (!message.Payload.Element.TryGetProperty("segments", out var segments) || segments.EnumerateArray().All(segment =>
            !segment.TryGetProperty("type", out var type) || type.GetString() != "tool"));
    private static string MessageText(StoredMessage message) => message.Payload.Element.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "";
    private static IEnumerable<StoredMessage> ExpandToolResults(DurableGraphSnapshot graph, IEnumerable<StoredMessage> rows)
    {
        var protocolChildren = graph.Messages
            .Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal) || m.Id.StartsWith("result_", StringComparison.Ordinal))
            .ToLookup(m => m.ParentId);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<StoredMessage> WalkSideChain(StoredMessage node, string runId)
        {
            if (node.RunId != runId || !emitted.Add(node.Id)) yield break;
            yield return node;
            foreach (var child in protocolChildren[node.Id].Where(c => c.RunId == runId)
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal))
                foreach (var nested in WalkSideChain(child, runId)) yield return nested;
        }
        foreach (var row in rows)
        {
            var toolRoots = protocolChildren[row.Id]
                .Where(c => c.RunId == row.RunId && c.Id.StartsWith("tool_", StringComparison.Ordinal))
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            if (toolRoots.Length > 0)
            {
                foreach (var root in toolRoots)
                    foreach (var item in WalkSideChain(root, row.RunId)) yield return item;
                bool inFlight = row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or
                    StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
                if (!inFlight && (!string.IsNullOrWhiteSpace(MessageText(row)) || HasUncommittedToolSegments(row)) &&
                    emitted.Add(row.Id))
                    yield return row;
                continue;
            }
            if (!emitted.Add(row.Id)) continue;
            yield return row;
            if (row.Role != StoredMessageRole.Model || IsNormalMessage(row)) continue;
            foreach (var result in graph.Messages.Where(m => m.ParentId == row.Id && m.RunId == row.RunId &&
                m.Role == StoredMessageRole.User && m.Status == StoredMessageStatus.Success).OrderBy(m => m.RunSequence))
                if (emitted.Add(result.Id)) yield return result;
        }
    }

    private static bool HasUncommittedToolSegments(StoredMessage message) =>
        message.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(segment => segment.ValueKind == JsonValueKind.Object &&
            segment.TryGetProperty("type", out var type) && type.GetString() == "tool" &&
            !segment.TryGetProperty("toolRoundId", out _));

    private static string RetainedText(IEnumerable<StoredMessage> suffix) => string.Join("\n\n", suffix.Select(RetainedMessage));
    internal static string RetainedMessage(StoredMessage message)
    {
        var payload = message.Payload.Element;
        bool request = message.Id.StartsWith("tool_", StringComparison.Ordinal);
        bool result = message.Id.StartsWith("result_", StringComparison.Ordinal);
        string text;
        if (request || result)
        {
            string label = request ? "Assistant tool request" : "Tool result";
            var tools = OpenAiChatContext.ToolSegments(payload).ToArray();
            text = tools.Length == 0 ? $"[{label}]\n" + MessageText(message) : string.Join("\n\n", tools.Select(tool =>
            {
                string name = Field(tool, "toolName");
                if (string.IsNullOrWhiteSpace(name)) name = "unknown";
                return $"[{label}: {name}]\n" + Field(tool, request ? "toolArgs" : "toolResult");
            }));
        }
        else text = (message.Role == StoredMessageRole.User ? "[User]\n" : "[Assistant]\n") + MessageText(message);
        if (payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
            text += $"\n[Attached images: {images.GetArrayLength()}]";
        return text;

        static string Field(JsonElement item, string key) => item.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
    }

    internal static string CompactText(string text, bool success, string retained)
    {
        string clean = NormalizeCompactOutput(text);
        if (!success || string.IsNullOrWhiteSpace(clean)) return clean;
        return retained.Length == 0 ? clean.Trim() : clean.Trim() + "\n\n--- Recent messages (verbatim) ---\n\n" + retained;
    }

    private static string NormalizeCompactOutput(string text)
    {
        const string start = "<context_summary>";
        const string end = "</context_summary>";
        string candidate = text.TrimStart();
        if (candidate.Length == 0) return text;
        if (start.StartsWith(candidate, StringComparison.Ordinal)) return "";
        if (!candidate.StartsWith(start, StringComparison.Ordinal)) return text;
        var body = candidate[start.Length..];
        if (body.StartsWith("\r\n", StringComparison.Ordinal)) body = body[2..];
        if (body.StartsWith('\n')) body = body[1..];
        int closing = body.LastIndexOf(end, StringComparison.Ordinal);
        if (closing >= 0 && body.AsSpan(closing + end.Length).IsWhiteSpace()) return body[..closing].TrimEnd();
        for (int length = Math.Min(end.Length - 1, body.Length); length > 0; length--)
        {
            if (!end.AsSpan().StartsWith(body.AsSpan(^length), StringComparison.Ordinal)) continue;
            body = body[..^length];
            if (body.EndsWith("\r\n", StringComparison.Ordinal)) body = body[..^2];
            if (body.EndsWith('\n')) body = body[..^1];
            break;
        }
        return body;
    }
}
