using static Agora.Execution.WebBrowserJson;
using System.Text.Json;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class WebBrowserState(DesktopRuntime runtime)
{
    internal object Display()
    {
        var appearance = runtime.ReadAppearanceOptions();
        // Android WebDisplayContext.toEvent: the phone's own live-timer templates in the app
        // language; the browser formats the running seconds.
        string language = Language(runtime);
        return new
        {
            type = "display", toolCallDisplayMode = appearance.ToolDisplay,
            thinkingSegmentDisplayMode = appearance.ThinkingDisplay, autoExpandActiveGroup = appearance.AutoExpand,
            appearance.AutoWrapCodeBlocks, blurEffectsEnabled = appearance.Blur, appearance.ReduceMotion,
            appearance.StickToBottom, subagentCapsuleDisplayMode = runtime.GroupSubagents ? "grouped" : "individual",
            liveThinking = new
            {
                seconds = ToolStrings.Get(language, "thinking_for_seconds_ellipsis"),
                minutes = ToolStrings.Get(language, "thinking_for_minutes_ellipsis"),
                hours = ToolStrings.Get(language, "thinking_for_hours_ellipsis")
            }
        };
    }

    private readonly Dictionary<string, string?> displayedDelivery = new(StringComparer.Ordinal);

    // Ignore peer heartbeats and changes outside this browser's loaded page.
    internal bool DeliveryNeedsRefresh() =>
        displayedDelivery.Any(item => DeliveryStatus(item.Key) != item.Value);

    private string? DeliveryStatus(string id) =>
        runtime.BrowserSync?.ChatStatus(id) is { Length: > 0 } status ? status : null;

    internal object Catalog(int listLimit)
    {
        var rows = runtime.ReadChatCatalog(limit: checked(listLimit + 1));
        var running = runtime.ReadGeneratingConversations();
        var interactions = DrawerInteractions(rows);
        displayedDelivery.Clear();
        foreach (var row in rows.Take(listLimit)) displayedDelivery[row.Id] = DeliveryStatus(row.Id);
        return new
        {
            type = "conversations", limit = listLimit, hasMore = rows.Count > listLimit,
            items = rows.Take(listLimit).Select(row => new
            {
                row.Id, row.Title, generating = running.Contains(row.Id), unread = row.HasUnreadGeneration,
                isPinned = Value(row.Payload.Element, "isPinned").ValueKind == JsonValueKind.True,
                interaction = DrawerInteraction(interactions, row.Id), syncStatus = displayedDelivery[row.Id]
            })
        };
    }
    // Android DrawerConversationIndicator.observeDrawerInteractions + drawerInteraction: pending
    // questions and shell approvals mark their conversation, a pending child marks its visible
    // parent, and an approval outranks a question. A request with no conversation marks every row.
    private (Dictionary<string, string> ByConversation, string? Global) DrawerInteractions(
        IReadOnlyList<StoredConversation> rows)
    {
        var byConversation = new Dictionary<string, string>(StringComparer.Ordinal);
        string? global = null;
        void Put(string conversationId, string kind)
        {
            if (conversationId.Length == 0) global = kind;
            else byConversation[conversationId] = kind;
        }
        foreach (var request in runtime.Questions.Requests) Put(request.ConversationId, "question");
        if (runtime.ShellConfirmation.Pending is { } shell) Put(shell.ConversationId, "approval");
        if (byConversation.Count == 0) return (byConversation, global);
        foreach (var id in byConversation.Keys.ToArray())
        {
            var chat = rows.FirstOrDefault(row => row.Id == id) ?? runtime.Store.ReadChatHeader(id);
            var parent = SqliteConversationStore.AgentParent(chat);
            if (parent is not null && byConversation.GetValueOrDefault(parent) != "approval")
                byConversation[parent] = byConversation[id];
        }
        return (byConversation, global);
    }
    private static string? DrawerInteraction((Dictionary<string, string> ByConversation, string? Global) kinds, string id)
    {
        bool ownApproval = kinds.ByConversation.GetValueOrDefault(id) == "approval";
        if (ownApproval || kinds.Global == "approval") return "approval";
        return kinds.ByConversation.GetValueOrDefault(id) ?? kinds.Global;
    }

    internal object Controls(string target, OpenAiChatConfiguration? config)
    {
        var selected = runtime.ReadChatThinking(target);
        var capabilities = config?.ControlsFor(selected) ?? ModelControls.Unavailable;
        var thinking = config?.DisplayThinking(selected) ?? new DesktopThinkingOptions(Enabled: false);
        // Android WebUiSync.kt: tiers and the displayed tier both run through the model's
        // published list, which only an official OpenAI endpoint can prove.
        string model = config?.ApiModel ?? "";
        bool official = config is not null && config.ThinkingFamily() == ThinkingProviderFamily.OpenAi;
        // The bundled browser opens the settings sheet only for non-empty effort lists.
        // A single, disabled tick keeps the budget slider reachable on budget-only models.
        string[] efforts = capabilities.Budget && capabilities.Efforts.Length == 0 ? [thinking.Effort] : capabilities.Efforts;
        return new
        {
            thinkingAvailable = capabilities.Thinking, thinkingCanDisable = capabilities.CanDisable,
            thinkingSupportsBudget = capabilities.Budget,
            displayedThinkingEnabled = thinking.Enabled, displayedThinkingLevel = thinking.Effort,
            thinkingEfforts = efforts, displayedThinkingBudgetEnabled = thinking.BudgetEnabled,
            displayedThinkingBudgetTokens = thinking.BudgetTokens, thinkingBudgetPresets = DesktopThinkingOptions.BudgetPresets,
            serviceTiers = DesktopThinkingOptions.AvailableServiceTiers(model, official),
            displayedServiceTier = OpenAiChatConfiguration.MappedServiceTier(selected.ServiceTier, model, official),
            openAiServiceTierAvailable = capabilities.ServiceTier, openAiServiceTierEnabled = thinking.ServiceTierEnabled,
            thinkingEnabled = selected.Enabled, thinkingLevel = selected.Effort,
            thinkingBudgetEnabled = selected.BudgetEnabled, thinkingBudgetTokens = selected.BudgetTokens,
            openAiServiceTier = selected.ServiceTier,
            contextWindow = runtime.EffectiveContextWindow(target, config),
            isGemini = config?.Protocol == ProviderProtocol.Gemini,
            googleSearchEnabled = runtime.ChatSwitch(target, "googleSearchEnabled"),
            codeExecutionEnabled = runtime.ChatSwitch(target, "codeExecutionEnabled"),
            webSearchEnabled = runtime.ChatSwitch(target, "webSearchEnabled"), webSearchAvailable = runtime.WebSearchEnabled,
            openAiWebSearchEnabled = runtime.ChatSwitch(target, "openAiWebSearchEnabled"),
            openAiWebSearchAvailable = config?.ResponsesApi == true || config?.SupportsDeepSeekSearch == true && thinking.Enabled,
            shellAvailable = runtime.ShellEnabled, shellEnabled = runtime.ChatSwitch(target, "shellEnabled")
        };
    }

    internal object Advanced(string target, DesktopModelReference? model = null)
    {
        var defaults = runtime.ReadGenerationDefaults(model);
        var overrides = runtime.ReadGenerationParameters(target);
        // Android WebUiSync.kt: the editor shows and labels the normalized budget, so a legacy
        // logical-window value must never reach the sheet as it was stored.
        var shownOverrides = overrides with
        {
            ContextWindow = overrides.ContextWindow is { } stored ? GenerationParameters.NormalizeContext(stored) : null
        };
        return new
        {
            overrides = shownOverrides, defaults, contextPresets = GenerationParameters.ContextPresets,
            contextLabels = GenerationParameters.ContextPresets.Select(value => ContextUsage.CompactLabel(value)),
            contextOverrideLabel = shownOverrides.ContextWindow is { } context ? ContextUsage.CompactLabel(context) : null,
            contextDefaultLabel = ContextUsage.CompactLabel(defaults.ContextWindow!.Value),
            maxTokensPresets = GenerationParameters.OutputPresets
        };
    }

    internal object? Compact(string? conversationId, ChatModelState models, BrowserMessagePath? page)
    {
        if (conversationId == null) return null;
        var options = runtime.ReadContextOptions();
        string? model = options.PreserveSystemPrompt ? models.Configuration?.Model : options.Model ?? models.Configuration?.Model;
        bool compacting = page?.Compacting == true;
        return new { modelId = model, options.Prompt, options.RetainCount, compacting,
            preserveContext = options.PreserveSystemPrompt };
    }

    internal object SystemPrompt(string target, DurableGraphSnapshot? graph) => new
    {
        selectedId = graph == null ? runtime.ReadConversationSystemPromptId(target) : Text(graph.Conversation.Payload.Element, "systemPromptId"),
        activeId = Text(runtime.Settings.Read().Element, "activeSystemPromptId"),
        items = runtime.ReadSystemPrompts().Select(prompt => new { prompt.Id, prompt.Title })
    };

    internal static string Language(DesktopRuntime runtime) => ToolStrings.Language(Text(runtime.Settings.Read().Element, "appLanguage"));
}
