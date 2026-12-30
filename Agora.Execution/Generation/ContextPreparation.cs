using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// One pricing and preparation path for the ring, automatic compaction
// and handoff after a committed tool batch.
internal sealed class ContextPreparation
{
    private readonly SqliteConversationStore store;
    private readonly DesktopSettingsStore settingsStore;
    private readonly RuntimeHost host;
    private readonly OpenAiChatGeneration generation;
    private readonly GenerationProjection projection;
    private readonly ChatToolCatalog catalog;
    private readonly ModelCatalogOperations models;
    private readonly Func<string, bool, bool> readSwitch;
    internal CompactCommands Compaction { get; }

    internal ContextPreparation(SqliteConversationStore store, DesktopSettingsStore settings,
        RuntimeHost host, OpenAiChatGeneration generation, GenerationProjection projection,
        ChatToolCatalog catalog, ModelCatalogOperations models, ChatToolPolicy policy)
    {
        this.store = store;
        settingsStore = settings;
        this.host = host;
        this.generation = generation;
        this.projection = projection;
        this.catalog = catalog;
        this.models = models;
        readSwitch = policy.ReadSwitch;
        Compaction = new(store, host, generation, (config, id) => projection.ResolveInstructions(config, id),
            catalog.Tools, models.CompactInputCapacity, new GenerationPreferences(settings, readSwitch).ReadContextOptions,
            CompactConfiguration);
    }

    public async Task<ExecutionRun?> CompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount = DesktopContextOptions.DefaultRetainCount, string compactPrompt = CompactDefaults.Prompt,
        bool preserveSystemPrompt = true, CancellationToken token = default, StoredMessage? expectedReplacement = null,
        bool automatic = false)
    {
        var prepared = await Compaction.PrepareAsync(conversationId, configuration, retainCount, compactPrompt,
            preserveSystemPrompt, token, expectedReplacement, automatic).ConfigureAwait(false);
        return prepared is null ? null : await host.OpenConversation(conversationId)
            .SendAsync(prepared.Request, prepared.Worker, token).ConfigureAwait(false);
    }

    public Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null) =>
        Compaction.DeleteAsync(conversationId, messageId, expected, token);

    public async Task<IReadOnlySet<string>> RetainedContextMessageIdsAsync(string conversationId, OpenAiChatConfiguration configuration, CancellationToken token = default)
    {
        var graph = store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : ChatPath.SelectBranch(graph).LastOrDefault();
        if (tail is null) return new HashSet<string>(StringComparer.Ordinal);
        return await OpenAiChatContext.RetainedMessageIdsAsync(graph!, tail.Id, projection.ResolveInstructions(configuration, conversationId),
            catalog.Tools(conversationId, configuration).PricingDefinitions(configuration), token).ConfigureAwait(false);
    }

    // Price the same projected messages and tool definitions without contacting a Provider.
    public async Task<ContextUsage> EstimateContextAsync(string conversationId, OpenAiChatConfiguration configuration,
        CancellationToken token = default, DurableGraphSnapshot? graph = null)
    {
        var settings = settingsStore.Read().Element;
        var resolved = projection.ResolveInstructions(configuration, conversationId);
        // Display already holds the live graph in memory; only price the durable
        // snapshot when no caller-owned graph was supplied.
        graph ??= store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : ChatPath.SelectBranch(graph).LastOrDefault();
        JsonArray messages;
        if (tail is not null)
            // Price the projection the next request will send: committed tool rounds keep their
            // settled shape and only calls still awaiting results are archived.
            messages = await OpenAiChatContext.CompileMessagesAsync(graph!, tail.Id, resolved, token, accountPendingTools: true).ConfigureAwait(false);
        else
        {
            messages = [];
            var prompt = await resolved.ResolveSystemPromptAsync(token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(prompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = prompt });
        }
        token.ThrowIfCancellationRequested();
        var payload = JsonSerializer.SerializeToElement(new { messages });
        var definitions = catalog.Tools(conversationId, configuration).PricingDefinitions(configuration);
        var estimate = ContextTokenEstimate.Measure(payload, definitions, resolved.ApiModel, resolved.InitialUserPrompt != null);
        return new ContextUsage(resolved.RequestTokenBudget!.Value, estimate.System, estimate.Tools, estimate.Messages,
            GenerationPreferences.SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting)
            { ImageEstimates = estimate.Images };
    }

    // Zero-usage projection for the not-yet-priced case (no model selected), so the
    // context ring stays clickable and its menu can still explain the budget.
    public ContextUsage EmptyContextUsage()
    {
        var settings = settingsStore.Read().Element;
        return new ContextUsage(projection.EffectiveContextWindow(null), 0, 0, 0,
            GenerationPreferences.SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting);
    }

    internal bool CompactEnabledByDefaultOrSetting => readSwitch("contextCompactEnabled", true);

    public OpenAiChatConfiguration CompactConfiguration(OpenAiChatConfiguration conversation, string? model, bool preserve)
    {
        if (preserve || string.IsNullOrWhiteSpace(model) || model == conversation.Model) return conversation;
        // A model selected from another provider must use that provider's endpoint and credentials.
        return models.ReadChatModels(model).Configuration ?? throw new InvalidOperationException("Select an available model");
    }

    internal async Task<PreparedGuidance?> PrepareAutomaticCompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        string? boundaryMessageId = null, bool allowLiveRun = false)
    {
        if (!CompactEnabledByDefaultOrSetting) return null;
        var graph = store.ReadSnapshot(conversationId);
        if (graph is null) return null;
        var selected = boundaryMessageId is null ? ChatPath.SelectBranch(graph) : ChatPath.Ancestors(graph, boundaryMessageId);
        if (selected.Count == 0) return null;
        var settings = settingsStore.Read().Element;
        int threshold = GenerationPreferences.SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100);
        int retain = GenerationPreferences.SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue);
        var resolved = projection.ResolveInstructions(configuration, conversationId);
        int budget = resolved.RequestTokenBudget!.Value;
        var messages = await OpenAiChatContext.CompileMessagesAsync(graph, selected[^1].Id, resolved,
            CancellationToken.None, accountPendingTools: true).ConfigureAwait(false);
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }),
            catalog.Tools(conversationId, configuration).PricingDefinitions(configuration), resolved.ApiModel, resolved.InitialUserPrompt != null);
        if (estimate.Total < (budget * (long)threshold + 99) / 100) return null;
        var prompt = GenerationPreferences.ReadCompactPrompt(settings);
        var model = settings.TryGetProperty("contextCompactModel", out var compactModel) && compactModel.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(compactModel.GetString()) ? compactModel.GetString()! : configuration.Model;
        var preserve = readSwitch("contextCompactPreserveSystemPrompt", true);
        var compact = CompactConfiguration(configuration, model, preserve);
        return await Compaction.PrepareAsync(conversationId, compact, retain, prompt,
            preserve, CancellationToken.None, automatic: true,
            boundaryMessageId: boundaryMessageId, allowLiveRun: allowLiveRun).ConfigureAwait(false);
    }

    internal async Task PrepareAfterToolsAsync(ExecutionContext context, OpenAiChatConfiguration configuration, AgentToolRegistry? tools)
    {
        var id = context.Identity.ConversationId;
        var session = host.OpenConversation(id);
        var source = store.ReadChatMessage(id, context.ModelMessageId) ?? throw new InvalidDataException("Tool graph is missing.");
        var model = source.Message ?? throw new InvalidOperationException("Tool model is missing.");
        PreparedGuidance? compact;
        try
        {
            compact = await PrepareAutomaticCompactAsync(id, configuration, model.Id, allowLiveRun: true).ConfigureAwait(false);
        }
        catch
        {
            await session.BlockAutomaticGuidanceAsync(context).ConfigureAwait(false);
            throw;
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        await session.HandoffToolBoundaryAsync(context, compact, _ =>
        {
            var current = store.ReadSnapshot(id)!;
            var parent = ChatPath.SelectBranch(current).Last();
            return new DirectSendRequest(id, Agora.Storage.JsonObjectPayload.Empty, configuration.Model,
                parent.Id, parent.RunId, expectedSelections: current.MessageSelections, persistInput: false, touchConversation: false);
        }, next => generation.ExecuteAutomationAsync(next, configuration, tools)).ConfigureAwait(false);
    }
}
