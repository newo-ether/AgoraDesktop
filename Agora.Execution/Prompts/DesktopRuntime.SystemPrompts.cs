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

    public InstructionFileStore Memories { get; private set; } = null!;
    public InstructionFileStore Skills { get; private set; } = null!;
    public InstructionFileStore ActiveMemory { get; private set; } = null!;
    private void InitializeInstructions()
    {
        Memories = new(Path.Combine(Paths.Root, "memories", "memory_db"), "memory_meta.json");
        ActiveMemory = new(Path.Combine(Paths.Root, "memories"), "active_meta.json");
        Skills = new(Path.Combine(Paths.Root, "skills", "skill_db"), "skill_meta.json");
    }

    public bool SkillReadEnabled => ReadSwitch("accessSkills", false);
    public bool SkillModifyPreference => ReadSwitch("accessSkillsModify", SkillReadEnabled);
    public bool SkillModifyEnabled => SkillReadEnabled && SkillModifyPreference;

    public AskUserController Questions { get; } = new();
    private AgentToolRegistry Tools(string conversationId, OpenAiChatConfiguration configuration) => BuildTools(conversationId, configuration, false);
    public bool ReplayReasoning => ReadSwitch("replayReasoningInHistory", false);

    private OpenAiChatConfiguration ResolveInstructions(OpenAiChatConfiguration configuration, string? conversationId = null, string? promptId = null)
    {
        // Resolve once per prepared Run, including continuations after a tool call.
        var shared = InstructionGrants is { } grants && Store.NewChatSync.Pair is { } pair &&
            Enumerable.Range(1, 4).Any(kind => grants.Enabled(pair, kind));
        object promptGate = new();
        Task<CompiledPrompt>? frozen = null;
        ValueTask<CompiledPrompt> Freeze(CancellationToken token)
        {
            if (!shared) return ResolveVoicePromptAsync(configuration, conversationId, token, promptId);
            lock (promptGate)
                return new(frozen ??= ResolveVoicePromptAsync(configuration, conversationId, token, promptId).AsTask());
        }
        var result = ConfigurePlan(ConfigureImages(ResolveGenerationParameters(configuration, conversationId)
            .WithPromptProjection(Freeze)
            .WithMediaRoot(Path.Combine(Paths.Root, "media"))), conversationId);
        result.ReplayReasoning = ReplayReasoning;
        result.ErrorLanguage = ToolStrings.Language(Settings.Read().Element.TryGetProperty("appLanguage", out var language)
            && language.ValueKind == System.Text.Json.JsonValueKind.String ? language.GetString() : null);
        if (conversationId != null)
            result.LocalFilesAvailable = () => CanLinkAttachments(conversationId);
        return result;
    }

    private IReadOnlyDictionary<string, string> BuildPromptValues(string? conversationId, string model, IEnumerable<string> referencedVariables)
    {
        var variables = referencedVariables.ToHashSet(StringComparer.Ordinal);
        string active = "";
        if (variables.Contains("active_memory") && ReadSwitch("accessActiveMemory", true))
            try
            {
                if (ActiveMemory.BlockedNames.Count != 0) throw new InvalidOperationException("Review the Active Memory conflict before sending.");
                active = ActiveMemory.Read("active_memory.md");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        return PromptTemplate.Values(DateTimeOffset.Now, model, active,
            variables.Contains("skill_catalog") && SkillReadEnabled ? Skills.SkillCatalog() : "",
            variables.Contains("memory_catalog") && ReadSwitch("accessSavedMemories", true) &&
                (conversationId == null || !DisabledGroups(ChatSettings(conversationId)).Contains("memory")) ? Memories.Catalog() : "");
    }
}
