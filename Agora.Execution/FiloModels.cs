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
    internal object FiloModels()
    {
        lock (automationGate)
        {
            var snapshot = Catalog(ProviderRoot());
            var catalog = snapshot.Chats(null, true);
            if (catalog.Configuration is { } selected) bindings.Track(catalog.Selected!.Reference.Provider, selected);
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
                    composer = config == null ? null : FiloComposer(config, defaults, null, composerDefaults with
                    {
                        Defaults = composerDefaults.Defaults with
                        {
                            ContextWindow = ModelContextDefaults.Resolve(settings, m.Reference, composerDefaults.Defaults.ContextWindow!.Value)
                        }
                    })
                };
            }).ToArray() };
        }
    }

    internal Task PatchFiloControlsAsync(StoredConversation chat, DesktopModelReference model, JsonElement command) =>
        Host.OpenConversation(chat.Id).InvokeAsync(() =>
        {
            lock (automationGate)
            {
                var root = ProviderRoot();
                var config = Catalog(root).Resolve(model, qualified: true) ?? throw new InvalidOperationException();
                bool selecting = command.TryGetProperty("model", out _);
                var selection = selecting ? new TaskProviderMap(root).Select(model.Prefixed) : default;
                if (command.TryGetProperty("composer", out _) && selecting)
                    throw new InvalidOperationException("Select the model before changing conversation controls.");
                var (patch, prompt) = FiloControlPatch(chat.Id, config, command, draft: false);
                if (!selecting && patch.Count == 0 && prompt == null) throw new InvalidOperationException();
                Store.PatchConversationSettings(chat.Id, patch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    requireIdle: patch.ContainsKey("contextWindow"), expected: chat, model: selecting ? model.Prefixed : null,
                    systemPromptId: prompt);
                if (selecting) bindings.Select(chat.Id, selection, config);
            }
            return true;
        });
}
