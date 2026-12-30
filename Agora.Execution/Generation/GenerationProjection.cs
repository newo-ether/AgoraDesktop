using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

// The request and the context display must resolve the same effective model
// options, prompt, attachment capabilities and per-conversation overrides.
internal sealed class GenerationProjection(SqliteConversationStore store, DesktopSettingsStore settingsStore,
    ChatControls controls, PromptLibrary library, ChatToolPolicy policy, ImageTools imageTools, string root)
{
    internal OpenAiChatConfiguration ResolveInstructions(OpenAiChatConfiguration configuration, string? conversationId = null, string? promptId = null)
    {
        // Resolve once per prepared Run, including continuations after a tool call.
        var shared = library.InstructionGrants is { } grants && store.NewChatSync.Pair is { } pair &&
            Enumerable.Range(1, 4).Any(kind => grants.Enabled(pair, kind));
        object promptGate = new();
        Task<CompiledPrompt>? frozen = null;
        ValueTask<CompiledPrompt> Freeze(CancellationToken token)
        {
            if (!shared) return ResolveVoicePromptAsync(configuration, conversationId, token, promptId);
            lock (promptGate)
                return new(frozen ??= ResolveVoicePromptAsync(configuration, conversationId, token, promptId).AsTask());
        }
        var result = ConfigurePlan(imageTools.ConfigureImages(ResolveGenerationParameters(configuration, conversationId)
            .WithPromptProjection(Freeze)
            .WithMediaRoot(Path.Combine(root, "media"))), conversationId);
        result.ReplayReasoning = policy.ReplayReasoning;
        result.ErrorLanguage = ToolStrings.Language(settingsStore.Read().Element.TryGetProperty("appLanguage", out var language)
            && language.ValueKind == System.Text.Json.JsonValueKind.String ? language.GetString() : null);
        if (conversationId != null)
            result.LocalFilesAvailable = () => policy.CanLinkAttachments(conversationId);
        return result;
    }

    private async ValueTask<CompiledPrompt> ResolveConversationPromptAsync(OpenAiChatConfiguration configuration, string? conversationId,
        CancellationToken token, string? promptId = null)
    {
        async ValueTask<CompiledPrompt> Fallback()
        {
            var text = await configuration.ResolveSystemPromptAsync(token).ConfigureAwait(false);
            return new(text is null ? null : PromptTemplate.ExpandLegacy(text,
                library.BuildPromptValues(conversationId, configuration.Model, PromptTemplate.LegacyVariables(text), controls)));
        }
        if (conversationId is null) return await Fallback().ConfigureAwait(false);
        string? selected = promptId ?? controls.ReadConversationSystemPromptId(conversationId);
        var settings = settingsStore.Read().Element;
        string? active = settings.TryGetProperty("activeSystemPromptId", out var activeId) && activeId.ValueKind == JsonValueKind.String ? activeId.GetString() : null;
        string? id = selected ?? active;
        if (id is null) return await Fallback().ConfigureAwait(false);
        if (library.BlockedPrompts.Contains(id)) throw new InvalidOperationException("Review the system prompt conflict before sending.");
        var item = controls.Prompts.ReadSystemPrompts().SingleOrDefault(item => item.Id == id);
        if (item is null) throw new InvalidOperationException("Selected system prompt is missing; it was not replaced silently.");
        var raw = settings.GetProperty("systemPrompts").EnumerateArray().Single(value => value.GetProperty("id").GetString() == id);
        return PromptTemplate.Compile(raw, library.BuildPromptValues(conversationId, configuration.Model, PromptTemplate.Variables(raw), controls));
    }

    private async ValueTask<CompiledPrompt> ResolveVoicePromptAsync(OpenAiChatConfiguration config, string? conversationId,
        CancellationToken token, string? promptId)
    {
        var prompt = await ResolveConversationPromptAsync(config, conversationId, token, promptId).ConfigureAwait(false);
        return library.ApplyVoice(prompt, conversationId);
    }

    private OpenAiChatConfiguration ConfigurePlan(OpenAiChatConfiguration config, string? id)
    {
        if (id != null && policy.PlanAfterCompact && !ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("todo"))
            config.Plan = new(policy.TodoEnabled, policy.GoalEnabled);
        return config;
    }

    public int EffectiveContextWindow(string? conversationId, OpenAiChatConfiguration? configuration = null)
    {
        if (conversationId != null && controls.GenerationDrafts.ReadGenerationParameters(conversationId).ContextWindow is int budget)
            return GenerationParameters.NormalizeContext(budget);
        var model = configuration == null ? null : DesktopModelReference.FromConfiguration(configuration);
        if (model == null && conversationId != null && store.ReadChatHeader(conversationId)?.ModelId is string id)
            model = DesktopModelReference.TryParse(id, out var reference) ? reference : new("", id);
        return controls.Preferences.ReadGenerationDefaults(model).ContextWindow!.Value;
    }

    private OpenAiChatConfiguration ResolveGenerationParameters(OpenAiChatConfiguration configuration, string? conversationId)
    {
        var overrides = conversationId is null ? new GenerationParameters() : controls.GenerationDrafts.ReadGenerationParameters(conversationId);
        var values = overrides.Inherit(controls.Preferences.ReadGenerationDefaults(DesktopModelReference.FromConfiguration(configuration)));
        var budget = overrides.ContextWindow is int chat ? GenerationParameters.NormalizeContext(chat) : values.ContextWindow!.Value;
        var options = JsonNode.Parse(configuration.Options.Json)!.AsObject();
        foreach (var (value, wire) in new[] { (values.Temperature, "temperature"), (values.TopP, "top_p"),
            (values.FrequencyPenalty, "frequency_penalty"), (values.PresencePenalty, "presence_penalty"), ((double?)values.MaxTokens, "max_tokens") })
        {
            if (value is null) continue;
            bool penalty = wire is "frequency_penalty" or "presence_penalty";
            if (penalty && configuration.Protocol is ProviderProtocol.Anthropic or ProviderProtocol.Ollama or ProviderProtocol.OpenAiResponses) continue;
            string? nested = configuration.Protocol == ProviderProtocol.Gemini ? "generationConfig" : configuration.Protocol == ProviderProtocol.Ollama ? "options" : null;
            string target = configuration.Protocol == ProviderProtocol.Gemini ? wire switch
            { "top_p" => "topP", "max_tokens" => "maxOutputTokens", "frequency_penalty" => "frequencyPenalty", "presence_penalty" => "presencePenalty", _ => wire }
                : configuration.Protocol == ProviderProtocol.Ollama && wire == "max_tokens" ? "num_predict" : wire;
            if (nested is not null && options[nested] is JsonObject container) container.Remove(target);
            if (configuration.ResponsesApi && wire == "max_tokens") options.Remove("max_output_tokens");
            options[wire] = wire == "max_tokens" ? JsonValue.Create(checked((int)value.Value)) : JsonValue.Create(value.Value);
        }
        ApplyGenerationControls(configuration, options, conversationId);
        return configuration.WithProtocolOptions(new JsonObjectPayload(options.ToJsonString()), configuration.Protocol)
            .WithContextBudget(budget);
    }

    private void ApplyGenerationControls(OpenAiChatConfiguration configuration, JsonObject options, string? conversationId)
    {
        var settings = settingsStore.Read().Element;
        bool configured = new[] { "thinkingEnabled", "thinkingLevel", "thinkingBudgetEnabled", "thinkingBudgetTokens" }
            .Any(key => settings.TryGetProperty(key, out _));
        var overrides = conversationId is null ? new JsonObject() : controls.ChatSettings(conversationId);
        configuration.ApplyGenerationControls(options, controls.ChatThinking(overrides), configured ||
            overrides.Any(pair => pair.Key.StartsWith("thinking", StringComparison.Ordinal)));
    }
}
