using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

// The phone sees resolved controls, never the provider configuration or raw chat settings.
public sealed partial class DesktopRuntime
{
    private sealed record ComposerValues(GenerationParameters Defaults, bool? Shell, bool? WebSearch,
        bool CodeExecution, bool GoogleSearch, bool NativeSearch);

    private ComposerValues ComposerDefaults() => ComposerValuesFor(new());

    private ComposerValues ComposerValuesFor(JsonObject settings, DesktopModelReference? model = null) => new(
        ReadGenerationDefaults(model),
        ShellEnabled ? ChatSwitch(settings, "shellEnabled") : null,
        WebSearchEnabled ? ChatSwitch(settings, "webSearchEnabled") : null,
        ChatSwitch(settings, "codeExecutionEnabled"), ChatSwitch(settings, "googleSearchEnabled"),
        ChatSwitch(settings, "openAiWebSearchEnabled"));

    // Read the tier, reasoning level and every other control from one conversation snapshot.
    internal (FiloModelOptions Options, object? Composer) FiloControls(
        OpenAiChatConfiguration? config, StoredConversation chat, bool includeComposer)
    {
        var settings = chat.Payload.Element.TryGetProperty("conversationSettings", out var raw) &&
            raw.ValueKind == JsonValueKind.Object ? JsonNode.Parse(raw.GetRawText())!.AsObject() : new JsonObject();
        var thinking = ChatThinking(settings);
        var composer = includeComposer && config != null
            ? FiloComposer(config, thinking, settings, ComposerValuesFor(settings, ContextModel(config)),
                chat.Payload.Element.TryGetProperty("systemPromptId", out var prompt) ? prompt.GetString() : null) : null;
        return (FiloModelOptions.Read(config, thinking), composer);
    }

    private static object FiloComposer(OpenAiChatConfiguration config, DesktopThinkingOptions thinking,
        JsonObject? settings, ComposerValues values, string? systemPromptId = null)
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
            disabledGroups = DisabledGroups(settings ?? new()).Where(IsIndependentToolGroup).Order(StringComparer.Ordinal),
            parameters, values.Defaults
        };
    }

    // Generating the catalog builds native definitions and prices each one. Do this only
    // for an explicit Tools sheet read, outside the streaming projection and model list.
    internal object FiloTools(string? id, OpenAiChatConfiguration config)
    {
        var groups = ChatTools(id ?? Guid.NewGuid().ToString("N"), config);
        return new
        {
            model = config.Model,
            toolSetTokens = ModelTokenCosts.For("provider:" + config.ApiModel).ToolSetOverhead,
            groups = groups.Select(group => new
            {
                group.Id, group.Unavailable, group.CatalogEnabled,
                tools = group.Tools.Select(tool => new { tool.Name, tool.Description, tool.Tokens })
            })
        };
    }

    private static bool IsIndependentToolGroup(string key) =>
        key is "memory" or "skills" or HistoryGroup or "image" or "todo" or "subagent" or "automation" or "ask_user" or "mcp";
}
