using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Project the controls from the same endpoint policy used to build model requests.
internal sealed record FiloModelOptions(string[] Efforts, string? Effort, string[] Tiers, string? Tier)
{
    internal static FiloModelOptions Read(OpenAiChatConfiguration? config, DesktopThinkingOptions settings)
    {
        if (config == null) return new([], null, [], null);
        var controls = config.ControlsFor(settings);
        var displayed = config.DisplayThinking(settings);
        var efforts = controls.Thinking ? controls.Efforts.ToList() : [];
        if (controls.Thinking && controls.CanDisable)
        {
            // Toggle-only models need one enabled value for the common Remote switch.
            if (efforts.Count == 0) efforts.Add("medium");
            if (!efforts.Contains("none")) efforts.Insert(0, "none");
        }
        string? effort = !displayed.Enabled && efforts.Contains("none") ? "none" :
            efforts.Contains(displayed.Effort) ? displayed.Effort : efforts.FirstOrDefault(item => item != "none");
        var official = config.ThinkingFamily() == ThinkingProviderFamily.OpenAi;
        string[] tiers = controls.ServiceTier ? DesktopThinkingOptions.AvailableServiceTiers(config.ApiModel, official) : [];
        var tier = displayed.ServiceTierEnabled
            ? OpenAiChatConfiguration.MappedServiceTier(displayed.ServiceTier, config.ApiModel, official) : null;
        return new(efforts.ToArray(), effort, tiers, tier);
    }

    internal JsonObject Patch(JsonElement command)
    {
        JsonObject patch = new();
        if (command.TryGetProperty("effort", out var level))
        {
            var value = level.GetString();
            if (value == null || !Efforts.Contains(value)) throw new InvalidOperationException();
            patch["thinkingEnabled"] = value != "none";
            if (value != "none") patch["thinkingLevel"] = value;
        }
        if (command.TryGetProperty("serviceTier", out var tier))
        {
            var value = tier.GetString();
            if (value != null && !Tiers.Contains(value)) throw new InvalidOperationException();
            patch["openAiServiceTierEnabled"] = value != null;
            if (value != null) patch["openAiServiceTier"] = value;
        }
        return patch;
    }
}

internal sealed class FiloModels(ModelCatalogOperations modelCatalog, DesktopSettingsStore settingsStore,
    ChatControls controls, Func<string, OpenAiChatConfiguration, ChatToolGroup[]> readTools, Func<string, bool> blocked,
    Func<string, OpenAiChatConfiguration, CancellationToken, Task<ContextUsage>> estimate)
{
    private FiloComposer.Values ComposerValuesFor(JsonObject settings, DesktopModelReference? model = null) => new(
        controls.Preferences.ReadGenerationDefaults(model),
        controls.ShellEnabled ? controls.ChatSwitch(settings, "shellEnabled") : null,
        controls.WebSearchEnabled ? controls.ChatSwitch(settings, "webSearchEnabled") : null,
        controls.ChatSwitch(settings, "codeExecutionEnabled"), controls.ChatSwitch(settings, "googleSearchEnabled"),
        controls.ChatSwitch(settings, "openAiWebSearchEnabled"));

    // Read the tier, reasoning level and every other control from one conversation snapshot.
    internal (FiloModelOptions Options, object? Composer) Project(
        OpenAiChatConfiguration? config, StoredConversation chat, bool includeComposer)
    {
        var settings = chat.Payload.Element.TryGetProperty("conversationSettings", out var raw) &&
            raw.ValueKind == JsonValueKind.Object ? JsonNode.Parse(raw.GetRawText())!.AsObject() : new JsonObject();
        var thinking = controls.ChatThinking(settings);
        var composer = includeComposer && config != null
            ? FiloComposer.Project(config, thinking, settings, ComposerValuesFor(settings, DesktopModelReference.FromConfiguration(config)),
                chat.Payload.Element.TryGetProperty("systemPromptId", out var prompt) ? prompt.GetString() : null) : null;
        return (FiloModelOptions.Read(config, thinking), composer);
    }

    // Generating the catalog builds native definitions and prices each one. Do this only
    // for an explicit Tools sheet read, outside the streaming projection and model list.
    internal object Tools(string? id, OpenAiChatConfiguration config)
    {
        var groups = readTools(id ?? Guid.NewGuid().ToString("N"), config);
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

    internal FiloControlChanges Patch(string id, OpenAiChatConfiguration config, JsonElement command,
        bool draft, JsonObject? expectedSettings = null) =>
        new FiloComposerPatch(controls.ChatThinking, prompt => !blocked(prompt) &&
            controls.Prompts.ReadSystemPrompts().Any(p => p.Id == prompt), () => controls.WebSearchEnabled,
            () => controls.ShellEnabled, () => readTools(id, config)).Parse(config, command, draft, expectedSettings);

    internal object Read() =>
        modelCatalog.ReadChatProjection(null, true, (snapshot, catalog) =>
        {
            var defaults = controls.Preferences.ReadThinkingOptions();
            var composerDefaults = ComposerValuesFor(new());
            var settings = settingsStore.Read().Element;
            return new { models = catalog.Choices.Select(m =>
            {
                var config = snapshot.Resolve(m.Reference, qualified: true);
                var options = FiloModelOptions.Read(config, defaults);
                return new
                {
                    id = m.Reference.Prefixed, name = m.Label, isDefault = catalog.Selected == m,
                    reasoningEfforts = options.Efforts, defaultReasoningEffort = options.Effort,
                    serviceTiers = options.Tiers.Select(t => new
                    {
                        id = t, name = t == "ultrafast" ? "Ultra Fast" : char.ToUpperInvariant(t[0]) + t[1..], description = ""
                    }),
                    defaultServiceTier = options.Tier,
                    composer = config == null ? null : FiloComposer.Project(config, defaults, null, composerDefaults with
                    {
                        Defaults = composerDefaults.Defaults with
                        {
                            ContextWindow = ModelContextDefaults.Resolve(settings, m.Reference, composerDefaults.Defaults.ContextWindow!.Value)
                        }
                    })
                };
            }).ToArray() };
        });

    internal async Task<object> PreviewAsync(OpenAiChatConfiguration config, bool draft,
        JsonElement command, CancellationToken token)
    {
        var prompts = controls.Prompts.ReadSystemPrompts().Where(item => !blocked(item.Id))
            .Select(item => new { item.Id, item.Title }).ToArray();
        var settings = settingsStore.Read().Element;
        var active = settings.TryGetProperty("activeSystemPromptId", out var global) ? global.GetString() : null;
        ContextUsage? sample = null;
        // A deleted or conflicted prompt must remain replaceable. Return the current
        // catalog with no estimate. Sending still validates the exact selection.
        bool stalePrompt = command.TryGetProperty("composer", out var composer) &&
            composer.TryGetProperty("systemPromptId", out var selected) &&
            selected.GetString() is { Length: > 0 } promptId && !prompts.Any(p => p.Id == promptId);
        if (draft && !stalePrompt)
        {
            string id = Guid.NewGuid().ToString("N");
            var changes = Patch(id, config, command, draft: true);
            sample = await controls.WithDraftAsync(id, changes.Settings, changes.SystemPromptId, () => estimate(id, config, token));
        }
        return new
        {
            model = config.Model, prompts, activeSystemPromptId = active,
            contextWindow = sample?.TokenBudget, contextTokens = sample?.EstimatedTokens,
            contextBreakdown = sample == null ? null : new
            {
                sample.SystemTokens, sample.ToolTokens, sample.MessageTokens,
                sample.CompactEnabled, sample.CompactThresholdPercent
            }
        };
    }
}
