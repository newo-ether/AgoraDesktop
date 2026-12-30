using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime : IGenerationSettings, IContextSettings, ITitleSettings, IAgentSettings, IImageModels
{
    // The selector needs the same filtered and ordered choices as chat, without
    // exposing the selected provider's authenticated configuration to settings.
    IReadOnlyList<ChatModelChoice> IChatModelChoices.ReadChoices() => ReadChatModels(null).Choices;

    private GenerationPreferences Preferences => new(Settings, ReadSwitch);
    private GenerationWorkspace? generationWorkspace;
    private GenerationWorkspace GenerationDrafts => LazyInitializer.EnsureInitialized(ref generationWorkspace, () =>
        new GenerationWorkspace(Store, Host, id => draftControls.GetValueOrDefault(id), ReadGenerationDefaults));

    private void MigrateCompactPrompt() => Preferences.MigrateCompactPrompt();
    public void SaveCompactDialog(string prompt, int retainCount, bool preserve, string? model) =>
        Preferences.SaveCompactDialog(prompt, retainCount, preserve, model);
    public DesktopContextOptions ReadContextOptions() => Preferences.ReadContextOptions();
    public void ConfigureContext(DesktopContextOptions options) => Preferences.ConfigureContext(options);
    public DesktopThinkingOptions ReadThinkingOptions() => Preferences.ReadThinkingOptions();
    public void ConfigureThinking(DesktopThinkingOptions options) => Preferences.ConfigureThinking(options);
    public bool AttachmentAsFile(string type) => Preferences.AttachmentAsFile(type);
    public void ConfigureAttachmentAsFile(string type, bool asFile) => Preferences.ConfigureAttachmentAsFile(type, asFile);
    public int? ModelContextOverride(DesktopModelReference model) => Preferences.ModelContextOverride(model);
    public GenerationParameters ReadGenerationDefaults(DesktopModelReference? model = null) =>
        Preferences.ReadGenerationDefaults(model);
    public void ConfigureGenerationDefault(string field, double? value) => Preferences.ConfigureGenerationDefault(field, value);

    public GenerationParameters ReadGenerationParameters(string conversationId) =>
        GenerationDrafts.ReadGenerationParameters(conversationId);
    public GenerationParameterEdit EditGenerationParameters(string id, DesktopModelReference? model) =>
        GenerationDrafts.EditGenerationParameters(id, model);
    public Task SetGenerationParametersAsync(string conversationId, GenerationParameters parameters, CancellationToken token = default) =>
        GenerationDrafts.SetGenerationParametersAsync(conversationId, parameters, token);

    internal static DesktopModelReference ContextModel(OpenAiChatConfiguration config) =>
        new(config.CatalogProvider ?? "", config.ApiModel);

    public int EffectiveContextWindow(string? conversationId, OpenAiChatConfiguration? configuration = null)
    {
        if (conversationId != null && ReadGenerationParameters(conversationId).ContextWindow is int budget)
            return GenerationParameters.NormalizeContext(budget);
        var model = configuration == null ? null : ContextModel(configuration);
        if (model == null && conversationId != null && Store.ReadChatHeader(conversationId)?.ModelId is string id)
            model = DesktopModelReference.TryParse(id, out var reference) ? reference : new("", id);
        return ReadGenerationDefaults(model).ContextWindow!.Value;
    }

    private OpenAiChatConfiguration ResolveGenerationParameters(OpenAiChatConfiguration configuration, string? conversationId)
    {
        var overrides = conversationId is null ? new GenerationParameters() : ReadGenerationParameters(conversationId);
        var values = overrides.Inherit(ReadGenerationDefaults(ContextModel(configuration)));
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
        var settings = Settings.Read().Element;
        bool configured = new[] { "thinkingEnabled", "thinkingLevel", "thinkingBudgetEnabled", "thinkingBudgetTokens" }
            .Any(key => settings.TryGetProperty(key, out _));
        var overrides = conversationId is null ? new JsonObject() : ChatSettings(conversationId);
        configuration.ApplyGenerationControls(options, ChatThinking(overrides), configured ||
            overrides.Any(pair => pair.Key.StartsWith("thinking", StringComparison.Ordinal)));
    }
}
