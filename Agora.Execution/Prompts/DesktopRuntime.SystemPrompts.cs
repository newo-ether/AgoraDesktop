using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record SystemPromptChoice(string Id, string Title, string Content);

public sealed partial class DesktopRuntime
{
    private SystemPromptCatalog Prompts => new(Settings);
    public IReadOnlyList<SystemPromptChoice> ReadSystemPrompts() => Prompts.ReadSystemPrompts();
    public JsonObjectPayload ReadSystemPromptDefinition(string id) => Prompts.ReadSystemPromptDefinition(id);
    public void InitializeDefaultSystemPrompt() => Prompts.InitializeDefaultSystemPrompt();
    public void SetDefaultSystemPrompt(string id) => Prompts.SetDefaultSystemPrompt(id);
    public void SaveSystemPromptDefinition(JsonObjectPayload definition, JsonObjectPayload? expected = null) =>
        Prompts.SaveSystemPromptDefinition(definition, expected);
    public void DeleteSystemPrompt(string id, JsonObjectPayload expected) => Prompts.DeleteSystemPrompt(id, expected);

    public static JsonObjectPayload CreateSystemPromptDraft(JsonObjectPayload? source = null, bool duplicate = false,
        bool builtIn = false, string? language = null) =>
        SystemPromptCatalog.CreateSystemPromptDraft(source, duplicate, builtIn, language);

    private readonly ConcurrentDictionary<string, string> draftSystemPrompts = new(StringComparer.Ordinal);

    public string? ReadConversationSystemPromptId(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var conversation = Store.ReadChatHeader(conversationId);
        if (conversation is null) return draftSystemPrompts.GetValueOrDefault(conversationId);
        return conversation.Payload.Element.TryGetProperty("systemPromptId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public Task SetConversationSystemPromptAsync(string conversationId, string? promptId, CancellationToken token = default) =>
        Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (promptId is not null && !ReadSystemPrompts().Any(item => item.Id == promptId))
                throw new InvalidOperationException("System prompt is no longer available.");
            var conversation = Store.ReadChatHeader(conversationId);
            if (conversation is not null) Store.SetConversationSystemPrompt(conversation, promptId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            else if (promptId is null) draftSystemPrompts.TryRemove(conversationId, out _);
            else draftSystemPrompts[conversationId] = promptId;
            return true;
        }, token);

    private JsonObjectPayload NewConversationPrompt(string conversationId, string? taskId) => new(new JsonObject
    {
        ["taskId"] = taskId,
        ["systemPromptId"] = draftSystemPrompts.GetValueOrDefault(conversationId),
        ["conversationSettings"] = InitialChatSettings(conversationId)
    }.ToJsonString());

    internal volatile HashSet<string> BlockedPrompts = [];
    private async ValueTask<CompiledPrompt> ResolveConversationPromptAsync(OpenAiChatConfiguration configuration, string? conversationId,
        CancellationToken token, string? promptId = null)
    {
        async ValueTask<CompiledPrompt> Fallback()
        {
            var text = await configuration.ResolveSystemPromptAsync(token).ConfigureAwait(false);
            return new(text is null ? null : PromptTemplate.ExpandLegacy(text,
                BuildPromptValues(conversationId, configuration.Model, PromptTemplate.LegacyVariables(text))));
        }
        if (conversationId is null) return await Fallback().ConfigureAwait(false);
        string? selected = promptId ?? ReadConversationSystemPromptId(conversationId);
        var settings = Settings.Read().Element;
        string? active = settings.TryGetProperty("activeSystemPromptId", out var activeId) && activeId.ValueKind == JsonValueKind.String ? activeId.GetString() : null;
        string? id = selected ?? active;
        if (id is null) return await Fallback().ConfigureAwait(false);
        if (BlockedPrompts.Contains(id)) throw new InvalidOperationException("Review the system prompt conflict before sending.");
        var item = ReadSystemPrompts().SingleOrDefault(item => item.Id == id);
        if (item is null) throw new InvalidOperationException("Selected system prompt is missing; it was not replaced silently.");
        var raw = settings.GetProperty("systemPrompts").EnumerateArray().Single(value => value.GetProperty("id").GetString() == id);
        return PromptTemplate.Compile(raw, BuildPromptValues(conversationId, configuration.Model, PromptTemplate.Variables(raw)));
    }
}
