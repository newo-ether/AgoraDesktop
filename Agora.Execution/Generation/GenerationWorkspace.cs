using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class GenerationWorkspace(SqliteConversationStore store, RuntimeHost host,
    Func<string, JsonObject?> readControls, Func<DesktopModelReference?, GenerationParameters> readDefaults)
{
    private readonly ConcurrentDictionary<string, GenerationParameters> draftGenerationParameters = new(StringComparer.Ordinal);

    internal JsonObject? Draft(string id) => draftGenerationParameters.GetValueOrDefault(id)?.ToJson();
    internal void Forget(string id) => draftGenerationParameters.TryRemove(id, out _);

    public GenerationParameters ReadGenerationParameters(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var conversation = store.ReadChatHeader(conversationId);
        if (conversation is null)
        {
            if (draftGenerationParameters.TryGetValue(conversationId, out var draft)) return draft;
            // Remote draft admission stages one atomic chat patch, including first-turn sampling options.
            return readControls(conversationId) is { } controls && controls.ContainsKey("contextWindow")
                ? GenerationParameters.Read(JsonSerializer.SerializeToElement(controls)) : new();
        }
        return GenerationParameters.FromConversation(conversation);
    }

    public Task SetGenerationParametersAsync(string conversationId, GenerationParameters parameters, CancellationToken token = default)
    {
        parameters.Validate();
        return host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (store.ReadChatHeader(conversationId) is null) draftGenerationParameters[conversationId] = parameters;
            else store.SetConversationGenerationParameters(conversationId, parameters, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        }, token);
    }

    public GenerationParameterEdit EditGenerationParameters(string id, DesktopModelReference? model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var target = store.ReadChatHeader(id);
        var initial = target == null ? ReadGenerationParameters(id) : GenerationParameters.FromConversation(target);
        return new(initial, readDefaults(model), draft => host.OpenConversation(id).MutateIdleGraphAsync(() =>
        {
            // A deleted conversation must never become a new draft. Equally,
            // a draft that has already started cannot receive a stale edit.
            if (target == null)
            {
                if (store.ReadChatHeader(id) != null || ReadGenerationParameters(id) != initial)
                    throw new InvalidOperationException("Conversation changed.");
                draftGenerationParameters[id] = draft;
            }
            else store.PatchConversationSettings(id, draft.ToJson(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                requireIdle: true, expected: target, expectedGeneration: initial);
            return true;
        }));
    }
}
