using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

// The phone sees resolved controls, never the provider configuration or raw chat settings.
internal static class FiloComposer
{
    internal sealed record Values(GenerationParameters Defaults, bool? Shell, bool? WebSearch,
        bool CodeExecution, bool GoogleSearch, bool NativeSearch);

    internal static object Project(OpenAiChatConfiguration config, DesktopThinkingOptions thinking,
        JsonObject? settings, Values values, string? systemPromptId = null)
    {
        var controls = config.ControlsFor(thinking);
        var shown = config.DisplayThinking(thinking);
        string? searchProvider = config.SupportsDeepSeekSearch ? "deepseek" : config.ResponsesApi ? "openai" : null;
        bool gemini = config.Protocol == ProviderProtocol.Gemini;
        var parameters = settings == null ? new GenerationParameters() :
            GenerationParameters.Read(JsonSerializer.SerializeToElement(settings));
        if (parameters.ContextWindow is int context)
            parameters = parameters with { ContextWindow = GenerationParameters.NormalizeContext(context) };
        return new
        {
            systemPromptId = systemPromptId ?? string.Empty,
            thinkingEnabled = controls.Thinking ? shown.Enabled : (bool?)null,
            controls.CanDisable, controls.Efforts, level = shown.Effort,
            budgetEnabled = controls.Budget ? shown.BudgetEnabled : (bool?)null,
            budgetTokens = controls.Budget ? shown.BudgetTokens : (int?)null, controls.RequiredBudget,
            tier = controls.ServiceTier ? OpenAiChatConfiguration.MappedServiceTier(shown.ServiceTier,
                config.ApiModel, config.ThinkingFamily() == ThinkingProviderFamily.OpenAi) : null,
            codeExecution = gemini ? values.CodeExecution : (bool?)null,
            googleSearch = gemini ? values.GoogleSearch : (bool?)null,
            searchProvider, nativeSearch = searchProvider != null ? values.NativeSearch : (bool?)null,
            values.Shell, values.WebSearch,
            disabledGroups = ChatToolGroups.DisabledGroups(settings ?? new()).Where(ChatToolGroups.Independent).Order(StringComparer.Ordinal),
            parameters, values.Defaults
        };
    }
}
