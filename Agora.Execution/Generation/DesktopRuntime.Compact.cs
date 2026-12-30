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
        IReadOnlyList<StoredMessage> selected = boundaryMessageId == null
            ? SelectedMessages(graph) : ChatPath.Ancestors(graph, boundaryMessageId);
        if (target != null)
        {
            if (!target.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Recompact requires a Compact target.", nameof(expectedReplacement));
            if (target.ConversationId != conversationId || !selected.Contains(target))
                throw new InvalidOperationException("Compact target changed.");
            if (target.ParentId != null) selected = selected.TakeWhile(row => row.Id != target.Id).ToArray();
        }
        if (selected.Count == 0) return null;
        var boundary = selected[^1];
        var retainedText = CompactHistory.RetainedText(graph, selected, retainCount, automatic);
        if (retainedText == null) return null;
        var resolved = ResolveInstructions(configuration, conversationId);
        var output = resolved.ForCompact(compactPrompt, preserveSystemPrompt,
            (text, success) => CompactHistory.CompactText(text, success, retainedText));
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

    internal async Task<ExecutionRun?> RecompactRemoteAsync(StoredMessage target, OpenAiChatConfiguration configuration,
        string revision, CancellationToken token, Action checkOwner)
    {
        var options = ReadContextOptions();
        var compact = CompactConfiguration(configuration, options.Model, options.PreserveSystemPrompt);
        var id = target.ConversationId;
        var prepared = await PrepareCompactAsync(id, compact, options.RetainCount, options.Prompt,
            options.PreserveSystemPrompt, token, target).ConfigureAwait(false);
        if (prepared == null) return null;
        var session = Host.OpenConversation(id);
        // Preparation may suspend. Recheck inside the mailbox, then hand off
        // the admitted run independently of the lifetime of the HTTP request.
        return await session.MutateIdleGraphAsync(() =>
        {
            ChatPath.CheckRevision(Store.ReadSnapshot(id), revision);
            checkOwner();
            return session.StartGraphGeneration(prepared, CancellationToken.None);
        }, token).ConfigureAwait(false);
    }

    public Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null) =>
        DeleteCompactAsync(conversationId, messageId, token, expected, null, null);

    internal Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token,
        StoredMessage? expected, string? revision, Action? checkOwner) =>
        Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (revision != null) ChatPath.CheckRevision(Store.ReadSnapshot(conversationId), revision);
            checkOwner?.Invoke();
            // Recompact retains the ID but replaces the run. The exact row
            // selected by the caller must survive the wait for this mailbox.
            if (expected != null && expected.Id != messageId) throw new InvalidOperationException("Compact target changed.");
            var target = expected ?? Store.ReadChatMessage(conversationId, messageId)?.Message;
            return target is not null && Store.DeleteCompact(conversationId, target, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }, token);
}
