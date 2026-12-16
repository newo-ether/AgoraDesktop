using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public static partial class OpenAiChatContext
{
    internal static async Task<IReadOnlySet<string>> RetainedMessageIdsAsync(DurableGraphSnapshot graph, string tail,
        OpenAiChatConfiguration configuration, JsonElement tools, CancellationToken token)
    {
        var sources = new Dictionary<JsonNode, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var messages = await CompileMessagesAsync(graph, tail, configuration, token, accountPendingTools: true, sources: sources).ConfigureAwait(false);
        var original = messages.ToArray();
        int start = TrimRequestMessages(messages, configuration, tools);
        return original.Skip(start).OfType<JsonNode>().Where(sources.ContainsKey)
            .SelectMany(node => sources[node]).ToHashSet(StringComparer.Ordinal);
    }
}

public sealed partial class DesktopRuntime
{
    public async Task<IReadOnlySet<string>> RetainedContextMessageIdsAsync(string conversationId, OpenAiChatConfiguration configuration, CancellationToken token = default)
    {
        var graph = Store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : SelectedMessages(graph).LastOrDefault();
        if (tail is null) return new HashSet<string>(StringComparer.Ordinal);
        return await OpenAiChatContext.RetainedMessageIdsAsync(graph!, tail.Id, ResolveInstructions(configuration, conversationId),
            JsonSerializer.SerializeToElement(Tools(conversationId, configuration).Definitions()), token).ConfigureAwait(false);
    }
}
