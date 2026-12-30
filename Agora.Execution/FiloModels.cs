using System.Security.Cryptography;
using System.Text;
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

    // Stage only this draft's overrides. Both the native estimate and first request
    // use the normal prompt compiler, tool inventory and per-chat budget.
    private async Task<T> WithFiloDraftAsync<T>(string id, FiloControlChanges? initial, Func<Task<T>> action)
    {
        bool controls = initial is { Settings.Count: > 0 };
        string? prompt = initial?.SystemPromptId;
        if (controls && !draftControls.TryAdd(id, initial!.Settings)) throw new InvalidOperationException();
        try
        {
            if (string.IsNullOrEmpty(prompt)) return await action().ConfigureAwait(false);
            if (!draftSystemPrompts.TryAdd(id, prompt)) throw new InvalidOperationException();
            try { return await action().ConfigureAwait(false); }
            finally { draftSystemPrompts.TryRemove(new(id, prompt)); }
        }
        finally
        {
            if (controls) draftControls.TryRemove(new(id, initial!.Settings));
        }
    }

    internal async Task<object> FiloComposerPreviewAsync(OpenAiChatConfiguration config, bool draft,
        JsonElement command, CancellationToken token)
    {
        var prompts = ReadSystemPrompts().Where(item => !BlockedPrompts.Contains(item.Id))
            .Select(item => new { item.Id, item.Title }).ToArray();
        var settings = Settings.Read().Element;
        var active = settings.TryGetProperty("activeSystemPromptId", out var global) ? global.GetString() : null;
        ContextUsage? sample = null;
        // A deleted or conflicted prompt must remain replaceable. Return the current
        // catalog with no estimate. Sending still validates the exact selection.
        bool stalePrompt = command.TryGetProperty("composer", out var controls) &&
            controls.TryGetProperty("systemPromptId", out var selected) &&
            selected.GetString() is { Length: > 0 } promptId && !prompts.Any(p => p.Id == promptId);
        if (draft && !stalePrompt)
        {
            string id = Guid.NewGuid().ToString("N");
            var changes = FiloControlPatch(id, config, command, draft: true);
            sample = await WithFiloDraftAsync(id, changes, () => EstimateContextAsync(id, config, token));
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

    private async Task<JsonObjectPayload> RemoteInputAsync(string conversationId, OpenAiChatConfiguration config,
        FiloUploads? files, string text, List<string> staged, CancellationToken token)
    {
        var input = new JsonObject { ["text"] = text };
        if (files is not null)
        {
            var ready = new List<DraftAttachment>();
            foreach (var (name, content) in files.Files)
            {
                var type = NativeDraftMediaProcessor.FileType(name);
                bool link = !config.ToolsDisabled && AttachmentAsFile(type) && CanLinkAttachments(conversationId);
                var id = Guid.NewGuid().ToString("N");
                var directory = Path.Combine(Paths.Root, "media", "drafts", id);
                Directory.CreateDirectory(directory);
                var source = Path.Combine(directory, "source" + Path.GetExtension(name));
                Store.BeginDraftPreparation(source);
                staged.Add(source);
                await ComposerImports.CopySourceAsync(content, source, token).ConfigureAwait(false);
                var item = new DraftAttachment(id, name, source, link ? source : null,
                    link ? "ready" : "processing", Type: type, AsFile: link);
                if (!link) item = await Imports.PrepareAsync(item, token).ConfigureAwait(false);
                if (item is { State: "selecting", Type: "pdf", Previews: { Count: > 0 } pages })
                    item = item with { State = "ready", Artifacts = pages, SelectedPages = Enumerable.Range(0, pages.Count).ToArray() };
                if (item is { State: "selecting", Type: "video", DurationMs: > 0 })
                {
                    var ms = item.DurationMs.Value;
                    var count = NativeDraftMediaProcessor.DefaultFrameCount(ms);
                    item = await Imports.PrepareAsync(item with { FrameCount = count, IntervalMs = ms / count }, token).ConfigureAwait(false);
                }
                if (item.State != "ready" || item.Path == null) throw new InvalidDataException();
                ready.Add(item);
            }
            var (images, metadata) = ComposerAttachmentPayload(conversationId, config, ready);
            input["images"] = images;
            input["attachmentMeta"] = new JsonObject { ["items"] = metadata }.ToJsonString();
        }
        return new JsonObjectPayload(input.ToJsonString());
    }
}
