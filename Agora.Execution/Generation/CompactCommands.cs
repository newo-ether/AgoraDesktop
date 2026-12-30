using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// Keep the displayed row, the graph it belonged to and the connection guard together.
internal sealed record RemoteCompactTarget(StoredMessage Marker, string Revision, Action CheckOwner);

internal sealed class CompactCommands(
    SqliteConversationStore store,
    RuntimeHost host,
    OpenAiChatGeneration generation,
    Func<OpenAiChatConfiguration, string, OpenAiChatConfiguration> resolveInstructions,
    Func<string, OpenAiChatConfiguration, AgentToolRegistry> tools,
    Func<OpenAiChatConfiguration, int?> inputCapacity,
    Func<DesktopContextOptions> readOptions,
    Func<OpenAiChatConfiguration, string?, bool, OpenAiChatConfiguration> compactConfiguration)
{
    internal async Task<PreparedGuidance?> PrepareAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount, string compactPrompt, bool preserveSystemPrompt, CancellationToken token,
        StoredMessage? expectedReplacement = null, bool automatic = false, string? boundaryMessageId = null, bool allowLiveRun = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainCount);
        ArgumentException.ThrowIfNullOrWhiteSpace(compactPrompt);
        var graph = store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("There is no conversation to compact.");
        if (!allowLiveRun && graph.Runs.Any(run => run.IsLive)) return null;
        // A retry replaces the run in place. Never upgrade a stale menu's ID
        // to the new run between choosing the row and preflighting this request.
        var target = expectedReplacement;
        IReadOnlyList<StoredMessage> selected = boundaryMessageId == null
            ? DesktopRuntime.SelectedMessages(graph) : ChatPath.Ancestors(graph, boundaryMessageId);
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
        var resolved = resolveInstructions(configuration, conversationId);
        var output = resolved.ForCompact(compactPrompt, preserveSystemPrompt,
            (text, success) => CompactHistory.CompactText(text, success, retainedText));
        var id = target?.Id ?? "compact_" + Guid.NewGuid().ToString("N");
        var request = new DirectSendRequest(conversationId, JsonObjectPayload.Empty, configuration.Model, boundary.Id,
            boundary.RunId, expectedSelections: graph.MessageSelections, outputMessageId: id,
            persistInput: false, touchConversation: !automatic, replaceOutput: target);
        output.CompactPlanJson = CompactPlanProjection.Capture(DesktopRuntime.ReadPlan(graph.Conversation));
        // Preserve the same tool definitions for a same-model compact. Execution remains prohibited
        // by ToolsDisabled, including when a provider ignores the summary instruction.
        var definitions = preserveSystemPrompt && graph.Conversation.ModelId == configuration.Model
            ? tools(conversationId, configuration) : null;
        output.CompactInputLimit = inputCapacity(output);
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

    internal async Task<ExecutionRun?> RecompactRemoteAsync(RemoteCompactTarget target,
        OpenAiChatConfiguration configuration, CancellationToken token)
    {
        var options = readOptions();
        var compact = compactConfiguration(configuration, options.Model, options.PreserveSystemPrompt);
        var prepared = await PrepareAsync(target.Marker.ConversationId, compact, options.RetainCount, options.Prompt,
            options.PreserveSystemPrompt, token, target.Marker).ConfigureAwait(false);
        if (prepared == null) return null;
        // Once admitted the run belongs to the conversation, independent of the HTTP request.
        return await MutateRemoteAsync(target, session => session.StartGraphGeneration(prepared, CancellationToken.None),
            token).ConfigureAwait(false);
    }

    internal Task<bool> DeleteRemoteAsync(RemoteCompactTarget target, CancellationToken token) =>
        MutateRemoteAsync(target, _ => DeleteMarker(target.Marker.ConversationId, target.Marker), token);

    private Task<T> MutateRemoteAsync<T>(RemoteCompactTarget target, Func<ConversationRuntime, T> mutate,
        CancellationToken token)
    {
        var id = target.Marker.ConversationId;
        var session = host.OpenConversation(id);
        return session.MutateIdleGraphAsync(() =>
        {
            ChatPath.CheckRevision(store.ReadSnapshot(id), target.Revision);
            target.CheckOwner();
            return mutate(session);
        }, token);
    }

    internal Task<bool> DeleteAsync(string conversationId, string messageId, StoredMessage? expected, CancellationToken token) =>
        host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            // Only ID-only callers may resolve the target after waiting for the mailbox.
            if (expected != null && expected.Id != messageId) throw new InvalidOperationException("Compact target changed.");
            var target = expected ?? store.ReadChatMessage(conversationId, messageId)?.Message;
            return target is not null && DeleteMarker(conversationId, target);
        }, token);

    private bool DeleteMarker(string conversationId, StoredMessage target) =>
        store.DeleteCompact(conversationId, target, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
}
