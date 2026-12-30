using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Native drafts and remote previews share the same override keys and cleanup rules.
internal sealed class ChatControls
{
    private readonly SqliteConversationStore store;
    private readonly RuntimeHost host;
    private readonly Func<string, bool, bool> readSwitch;
    internal GenerationPreferences Preferences { get; }
    internal SystemPromptCatalog Prompts { get; }
    internal GenerationWorkspace GenerationDrafts { get; }
    internal bool ShellEnabled => readSwitch("shellEnabled", true);
    internal bool WebSearchEnabled => readSwitch("webSearchEnabled", true);

    internal ChatControls(SqliteConversationStore store, RuntimeHost host, GenerationPreferences preferences,
        SystemPromptCatalog prompts, Func<string, bool, bool> readSwitch)
    {
        this.store = store;
        this.host = host;
        this.readSwitch = readSwitch;
        Preferences = preferences;
        Prompts = prompts;
        GenerationDrafts = new(store, host, id => draftControls.GetValueOrDefault(id), preferences.ReadGenerationDefaults);
    }

    private readonly ConcurrentDictionary<string, JsonObject> draftControls = new();

    internal JsonObject ChatSettings(string id) => store.ReadConversationSettings(id)
        ?? draftControls.GetValueOrDefault(id)?.DeepClone().AsObject() ?? new();

    private JsonObject? InitialChatSettings(string id)
    {
        var settings = GenerationDrafts.Draft(id);
        if (!draftControls.TryGetValue(id, out var draft)) return settings;
        settings ??= new();
        foreach (var pair in draft) settings[pair.Key] = pair.Value?.DeepClone();
        return settings;
    }

    private Task ChangeControlAsync(string id, Func<JsonObject, JsonObject> change) =>
        host.OpenConversation(id).InvokeAsync(() =>
        {
            var current = store.ReadConversationSettings(id);
            var patch = change(current ?? draftControls.GetValueOrDefault(id) ?? new());
            if (current is not null) store.PatchConversationSettings(id, patch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            else
            {
                var next = ChatSettings(id);
                foreach (var pair in patch) next[pair.Key] = pair.Value?.DeepClone();
                draftControls[id] = next;
            }
            return true;
        });

    internal DesktopThinkingOptions ChatThinking(JsonObject settings)
    {
        var defaults = Preferences.ReadThinkingOptions();
        return new(settings["thinkingEnabled"]?.GetValue<bool>() ?? defaults.Enabled,
            DesktopThinkingOptions.NormalizeEffort(ProviderCatalogJson.Text(settings, "thinkingLevel") ?? defaults.Effort),
            settings["thinkingBudgetEnabled"]?.GetValue<bool>() ?? defaults.BudgetEnabled,
            settings["thinkingBudgetTokens"]?.GetValue<int>() ?? defaults.BudgetTokens,
            settings["openAiServiceTierEnabled"]?.GetValue<bool>() ?? defaults.ServiceTierEnabled,
            DesktopThinkingOptions.NormalizeTier(ProviderCatalogJson.Text(settings, "openAiServiceTier") ?? defaults.ServiceTier));
    }

    public DesktopThinkingOptions ReadChatThinking(string id) => ChatThinking(ChatSettings(id));
    public bool ChatSwitch(string id, string key) => ChatSwitch(ChatSettings(id), key);

    internal bool ChatSwitch(JsonObject settings, string key) => key == "webSearchEnabled"
        ? WebSearchEnabled && (settings[key]?.GetValue<bool>() ?? true)
        : settings[key]?.GetValue<bool>() ?? readSwitch(key, key == "shellEnabled");

    public Task SetChatSwitchAsync(string id, string key, bool enabled)
    {
        if (key is not ("thinkingEnabled" or "thinkingBudgetEnabled" or "openAiServiceTierEnabled"
            or "codeExecutionEnabled" or "googleSearchEnabled" or "openAiWebSearchEnabled" or "webSearchEnabled" or "shellEnabled"))
            throw new ArgumentException("Unknown chat switch.");
        return ChangeControlAsync(id, current =>
        {
            var patch = new JsonObject { [key] = enabled };
            if (key == "thinkingEnabled" && enabled && ChatThinking(current).Effort == "none")
                patch["thinkingLevel"] = "medium";
            return patch;
        });
    }

    public Task SetChatLevelAsync(string id, string key, string level)
    {
        JsonNode value = key switch
        {
            "thinkingLevel" when DesktopThinkingOptions.Efforts.Contains(level, StringComparer.Ordinal)
                || level is "none" or "default" or DesktopThinkingOptions.PersistentEffort => JsonValue.Create(level),
            "openAiServiceTier" when DesktopThinkingOptions.ServiceTiers.Contains(level, StringComparer.Ordinal) => JsonValue.Create(level),
            "thinkingBudgetTokens" when int.TryParse(level, out int tokens) && DesktopThinkingOptions.BudgetPresets.Contains(tokens)
                => JsonValue.Create(tokens),
            _ => throw new ArgumentException("Unknown chat level.")
        };
        return ChangeControlAsync(id, _ => new JsonObject { [key] = value });
    }

    public Task SetChatToolGroupAsync(string id, string group, bool enabled) => ChangeControlAsync(id, settings =>
        ChatToolGroups.Patch(settings, new Dictionary<string, bool> { [group] = enabled }));

    private readonly ConcurrentDictionary<string, string> draftSystemPrompts = new(StringComparer.Ordinal);

    public string? ReadConversationSystemPromptId(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var conversation = store.ReadChatHeader(conversationId);
        if (conversation is null) return draftSystemPrompts.GetValueOrDefault(conversationId);
        return conversation.Payload.Element.TryGetProperty("systemPromptId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public Task SetConversationSystemPromptAsync(string conversationId, string? promptId, CancellationToken token = default) =>
        host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (promptId is not null && !Prompts.ReadSystemPrompts().Any(item => item.Id == promptId))
                throw new InvalidOperationException("System prompt is no longer available.");
            var conversation = store.ReadChatHeader(conversationId);
            if (conversation is not null) store.SetConversationSystemPrompt(conversation, promptId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            else if (promptId is null) draftSystemPrompts.TryRemove(conversationId, out _);
            else draftSystemPrompts[conversationId] = promptId;
            return true;
        }, token);

    internal JsonObjectPayload NewConversationPrompt(string conversationId, string? taskId) => new(new JsonObject
    {
        ["taskId"] = taskId,
        ["systemPromptId"] = draftSystemPrompts.GetValueOrDefault(conversationId),
        ["conversationSettings"] = InitialChatSettings(conversationId)
    }.ToJsonString());

    internal void ForgetDraft(string id)
    {
        GenerationDrafts.Forget(id);
        draftControls.TryRemove(id, out _);
        draftSystemPrompts.TryRemove(id, out _);
    }

    // Stage only this draft's overrides. Both the native estimate and first request
    // use the normal prompt compiler, tool inventory and per-chat budget.
    internal async Task<T> WithDraftAsync<T>(string id, JsonObject? patch, string? prompt, Func<Task<T>> action)
    {
        bool controls = patch is { Count: > 0 };
        if (controls && !draftControls.TryAdd(id, patch!)) throw new InvalidOperationException();
        try
        {
            if (string.IsNullOrEmpty(prompt)) return await action().ConfigureAwait(false);
            if (!draftSystemPrompts.TryAdd(id, prompt)) throw new InvalidOperationException();
            try { return await action().ConfigureAwait(false); }
            finally { draftSystemPrompts.TryRemove(new(id, prompt)); }
        }
        finally
        {
            if (controls) draftControls.TryRemove(new(id, patch!));
        }
    }
}
