namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public async Task<IReadOnlySet<string>> RetainedContextMessageIdsAsync(string conversationId, OpenAiChatConfiguration configuration, CancellationToken token = default)
    {
        var graph = Store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : SelectedMessages(graph).LastOrDefault();
        if (tail is null) return new HashSet<string>(StringComparer.Ordinal);
        return await OpenAiChatContext.RetainedMessageIdsAsync(graph!, tail.Id, ResolveInstructions(configuration, conversationId),
            Tools(conversationId, configuration).PricingDefinitions(configuration), token).ConfigureAwait(false);
    }
}
