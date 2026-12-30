using Agora.Storage;

namespace Agora.Execution;

internal sealed class ChatRequestFactory(SqliteConversationStore store, ChatControls controls,
    GenerationProjection projection, ChatToolCatalog catalog)
{
    internal IReadOnlySet<string> DisabledGroups(string id) => ChatToolGroups.DisabledGroups(controls.ChatSettings(id));

    internal PreparedGuidance Prepare(OpenAiChatGeneration generation, DirectSendRequest request,
        OpenAiChatConfiguration config, IReadOnlySet<string>? denied = null) =>
        generation.Prepare(request, projection.ResolveInstructions(config, request.ConversationId),
            catalog.BuildTools(request.ConversationId, config, false, denied));

    internal Task<ExecutionRun?> SendAsync(OpenAiChatGeneration generation, ConversationRuntime conversation,
        DirectSendRequest request, OpenAiChatConfiguration config, CancellationToken token) =>
        generation.SendAsync(conversation, request, projection.ResolveInstructions(config, request.ConversationId),
            token, catalog.Tools(request.ConversationId, config));

    internal DirectSendRequest BuildRequest(string conversationId, JsonObjectPayload input,
        OpenAiChatConfiguration configuration, string? parentMessageId, DraftConsumption? consumption = null, string? taskId = null)
    {
        var text = input.Element.GetProperty("text").GetString()!;
        if (string.IsNullOrWhiteSpace(text)) text = "New Chat";
        var graph = store.ReadSnapshot(conversationId);
        var selected = graph is null ? [] : ChatPath.SelectBranch(graph);
        var parent = parentMessageId is null ? selected.LastOrDefault() :
            graph?.Messages.SingleOrDefault(m => m.Id == parentMessageId)
                ?? throw new ArgumentException("Selected parent is missing.", nameof(parentMessageId));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new DirectSendRequest(conversationId,
            input, configuration.Model, parent?.Id, parent?.RunId,
            graph is null ? new StoredConversation(conversationId, ChatTitleService.InitialTitle(text), null, now, now, payload: controls.NewConversationPrompt(conversationId, taskId)) : null,
            graph?.Conversation.ModelId == configuration.Model ? null : configuration.Model, expectedSelections: graph?.MessageSelections, draftConsumption: consumption);
    }
}
