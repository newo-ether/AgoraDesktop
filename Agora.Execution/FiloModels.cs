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

public sealed partial class DesktopRuntime
{
    private FiloComposer.Values ComposerDefaults() => ComposerValuesFor(new());

    private FiloComposer.Values ComposerValuesFor(JsonObject settings, DesktopModelReference? model = null) => new(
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
            ? FiloComposer.Project(config, thinking, settings, ComposerValuesFor(settings, ContextModel(config)),
                chat.Payload.Element.TryGetProperty("systemPromptId", out var prompt) ? prompt.GetString() : null) : null;
        return (FiloModelOptions.Read(config, thinking), composer);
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

    internal FiloControlChanges FiloControlPatch(string id, OpenAiChatConfiguration config, JsonElement command,
        bool draft, JsonObject? expectedSettings = null) =>
        new FiloComposerPatch(ChatThinking, prompt => !BlockedPrompts.Contains(prompt) &&
            ReadSystemPrompts().Any(p => p.Id == prompt), () => WebSearchEnabled,
            () => ShellEnabled, () => ChatTools(id, config)).Parse(config, command, draft, expectedSettings);

    internal object FiloModels() =>
        ReadChatProjection(null, true, (snapshot, catalog) =>
        {
            var defaults = ReadThinkingOptions();
            var composerDefaults = ComposerDefaults();
            var settings = Settings.Read().Element;
            return new { models = catalog.Choices.Select(m =>
            {
                var config = snapshot.Resolve(m.Reference, qualified: true);
                var controls = FiloModelOptions.Read(config, defaults);
                return new
                {
                    id = m.Reference.Prefixed, name = m.Label, isDefault = catalog.Selected == m,
                    reasoningEfforts = controls.Efforts, defaultReasoningEffort = controls.Effort,
                    serviceTiers = controls.Tiers.Select(t => new
                    {
                        id = t, name = t == "ultrafast" ? "Ultra Fast" : char.ToUpperInvariant(t[0]) + t[1..], description = ""
                    }),
                    defaultServiceTier = controls.Tier,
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

    internal Task PatchFiloControlsAsync(StoredConversation chat, DesktopModelReference model, JsonElement command,
        CancellationToken token, Action checkOwner)
    {
        bool selecting = command.TryGetProperty("model", out _);
        if (command.TryGetProperty("composer", out _) && selecting)
            throw new InvalidOperationException("Select the model before changing conversation controls.");
        return ChangeConversationModelAsync(chat, model, selecting, config =>
        {
            var current = Store.ReadConversationSettings(chat.Id) ?? throw new InvalidOperationException();
            var (patch, prompt) = FiloControlPatch(chat.Id, config, command, draft: false, current);
            if (!selecting && patch.Count == 0 && prompt == null) throw new InvalidOperationException();
            return () =>
            {
                RemoteServices.Stopping.ThrowIfCancellationRequested();
                return Store.PatchConversationSettings(chat.Id, patch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    requireIdle: patch.ContainsKey("contextWindow"), expected: chat, expectedSettings: current,
                    model: selecting ? model.Prefixed : null, systemPromptId: prompt);
            };
        }, token, checkOwner);
    }
}
