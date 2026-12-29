using System.Text.Json;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private Task DisplayAsync()
    {
        var appearance = runtime.ReadAppearanceOptions();
        // Android WebDisplayContext.toEvent: the phone's own live-timer templates in the app
        // language; the browser formats the running seconds.
        string language = Language();
        return EmitAsync(new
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
        });
    }

    private readonly Dictionary<string, string?> displayedDelivery = new(StringComparer.Ordinal);

    // Ignore peer heartbeats and changes outside this browser's loaded page.
    private bool DeliveryNeedsRefresh() =>
        displayedDelivery.Any(item => DeliveryStatus(item.Key) != item.Value);

    private string? DeliveryStatus(string id) =>
        runtime.BrowserSync?.ChatStatus(id) is { Length: > 0 } status ? status : null;

    private Task CatalogAsync()
    {
        var rows = runtime.ReadChatCatalog(limit: checked(listLimit + 1));
        var running = runtime.ReadGeneratingConversations();
        var interactions = DrawerInteractions(rows);
        displayedDelivery.Clear();
        foreach (var row in rows.Take(listLimit)) displayedDelivery[row.Id] = DeliveryStatus(row.Id);
        return EmitAsync(new
        {
            type = "conversations", limit = listLimit, hasMore = rows.Count > listLimit,
            items = rows.Take(listLimit).Select(row => new
            {
                row.Id, row.Title, generating = running.Contains(row.Id), unread = row.HasUnreadGeneration,
                isPinned = Value(row.Payload.Element, "isPinned").ValueKind == JsonValueKind.True,
                interaction = DrawerInteraction(interactions, row.Id), syncStatus = displayedDelivery[row.Id]
            })
        });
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

    private HashSet<string> activeChildren = [];
    private Func<ComposerDraft, Task>? emitComposer;
    private string? displayedRun;

    // Queuing transfers draft ownership without changing the conversation graph.
    // Observe the selected mailbox before its first read so an enqueue or removal
    // from another client cannot be missed while this socket is projecting.
    private ConversationRuntime? queueSource;
    private QueuedMessage[] projectedQueue = [];

    private void QueueChanged() => Invalidate(Invalidation.Queue);

    private void ObserveQueue(ConversationRuntime? source)
    {
        if (queueSource == source) return;
        if (queueSource != null) queueSource.QueueChanged -= QueueChanged;
        queueSource = source;
        projectedQueue = [];
        if (source != null) source.QueueChanged += QueueChanged;
    }

    private async Task<bool> RefreshQueueAsync()
    {
        if (queueSource == null) return false;
        QueuedMessage[] items;
        try { items = await queueSource.ReadQueueAsync(); }
        catch (ObjectDisposedException)
        {
            // Conversation retirement owns the next full projection.
            ObserveQueue(null);
            Invalidate(Invalidation.Chat);
            return false;
        }
        if (projectedQueue.SequenceEqual(items)) return false;
        projectedQueue = items;
        return true;
    }

    private async Task RefreshAsync(BrowserMessagePath? settled = null)
    {
        var graph = conversationId == null ? null : settled?.Graph ?? runtime.Store.ReadSnapshot(conversationId);
        if (graph == null && conversationId != null)
        {
            await EmitAsync(new { type = "deleted", conversationId, seq });
            await OpenAsync(null);
            return;
        }
        var running = runtime.ReadGeneratingConversations();
        bool generating = running.Contains(Target);
        var models = runtime.ReadChatModels(graph?.Conversation.ModelId ?? newModel, true);
        var config = models.Configuration;
        ObserveQueue(graph == null ? null : runtime.Host.OpenConversation(Target));
        await RefreshQueueAsync();
        bool stopping = graph?.Runs.Any(run => run.StopRequestedAt != null && run.EndedAt == null) == true;
        var stopRequestId = graph?.Runs.FirstOrDefault(run => run.IsLive)?.Id;
        bool modelValid = config != null;
        var modelId = models.Selected?.Reference.Prefixed ?? "";
        var choices = models.Choices.ToDictionary(choice => choice.Reference.Prefixed, choice => choice.Label);
        var controls = Controls(config);
        var advanced = Advanced(models.Selected?.Reference);
        var page = graph == null ? null : settled ?? new BrowserMessagePath(graph);
        var compact = Compact(models, page);
        var systemPrompt = SystemPrompt(graph);
        // A draft revision changes neither graph nor controls. Reuse the last projected
        // state and only read this browser owner's draft when updating the composer.
        var owner = current ?? throw new InvalidOperationException("Missing browser draft.");
        emitComposer = async draft =>
        {
            // Capture IDs once. An upload may obtain its browser alias while
            // this frame is in flight. Only a successful frame owns actions.
            var attachments = draft.Attachments.Select(Attachment).ToArray();
            var displayed = attachments.Select((entry, index) =>
                (Id: entry["id"]!.GetValue<string>(), Item: draft.Attachments[index])).ToArray();
            await EmitAsync(new
            {
                type = "composer", conversationId, seq, phase = "IDLE", acceptedVersion, draft.Text, editRevision, actionId,
                modelValid, generating, stopping, stopRequestId, modelId, models = choices, queue = projectedQueue, attachments,
                controls, advanced, compact, systemPrompt, newChatSync = BrowserSyncChoice(draft), sandboxAttachments = false
            });
            owner.Display(displayed);
        };
        await emitComposer(runtime.ReadComposerDraft(Owner));
        displayedRun = stopRequestId;
        if (page != null)
        {
            await EmitAsync(new { type = "path", conversationId, seq, generating, messages = page.Entries() });
            await BodiesAsync(page);
            if (!generating && page.Graph.Conversation.HasUnreadGeneration)
                runtime.Store.MarkGenerationRead(page.Graph.Conversation, token);
        }
        var plan = DesktopRuntime.ReadPlan(graph?.Conversation);
        await EmitAsync(new { type = "todo", conversationId, seq, items = plan.Todos, plan.Goal });
        // Android WebUiSubagents.forwardSubagents: a child conversation lists its siblings,
        // naming the parent it belongs to; a top-level conversation lists its own children.
        string? agentParent = null;
        string agentOwner = Target;
        if (graph != null) (agentParent, agentOwner) = DesktopRuntime.SubagentScope(graph.Conversation);
        var agents = graph == null ? [] : runtime.Store.ReadAgents(agentOwner);
        Volatile.Write(ref activeChildren, agents.Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal));
        await EmitAsync(new
        {
            type = "subagents", conversationId, seq, parentConversationId = agentParent,
            items = graph == null ? [] : DesktopRuntime.AgentSummaries(agentOwner, agents, running)
        });
        await InteractionsAsync();
        if (!generating || contextTarget != Target) await ContextAsync(config, graph);
    }

    private string? contextTarget;
    private async Task ContextAsync(OpenAiChatConfiguration? config, DurableGraphSnapshot? graph)
    {
        contextTarget = Target;
        var usage = runtime.EmptyContextUsage();
        bool failed = false;
        try
        {
            if (config != null && conversationId != null) usage = await runtime.EstimateContextAsync(Target, config, token, graph);
        }
        catch (Exception e) when (e is not OperationCanceledException) { failed = true; }
        // Android WebUiContextAccounting.contextAccountingEvent: a failed projection has no figure and
        // no parts, and overCompactThreshold is only true against a real figure. Desktop prices
        // synchronously, so loading is always false.
        object[] parts = failed ? [] : usage.Parts.Select(part => (object)new { part.Key, part.Tokens, part.Label }).ToArray();
        await EmitAsync(new
        {
            type = "context", conversationId, seq, tokenBudget = usage.TokenBudget,
            budgetLabel = ContextUsage.CompactLabel(usage.TokenBudget),
            estimatedTokens = failed ? (long?)null : usage.EstimatedTokens,
            estimatedLabel = failed ? null : ContextUsage.CompactLabel(usage.EstimatedTokens),
            parts, compactThresholdPercent = usage.CompactThresholdPercent, compactEnabled = usage.CompactEnabled,
            overCompactThreshold = !failed && usage.OverCompactThreshold, loading = false, failed
        });
    }

    internal object Controls(OpenAiChatConfiguration? config)
    {
        var selected = runtime.ReadChatThinking(Target);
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
            contextWindow = runtime.EffectiveContextWindow(Target, config),
            isGemini = config?.Protocol == ProviderProtocol.Gemini,
            googleSearchEnabled = runtime.ChatSwitch(Target, "googleSearchEnabled"),
            codeExecutionEnabled = runtime.ChatSwitch(Target, "codeExecutionEnabled"),
            webSearchEnabled = runtime.ChatSwitch(Target, "webSearchEnabled"), webSearchAvailable = runtime.WebSearchEnabled,
            openAiWebSearchEnabled = runtime.ChatSwitch(Target, "openAiWebSearchEnabled"),
            openAiWebSearchAvailable = config?.ResponsesApi == true || config?.SupportsDeepSeekSearch == true && thinking.Enabled,
            shellAvailable = runtime.ShellEnabled, shellEnabled = runtime.ChatSwitch(Target, "shellEnabled")
        };
    }

    private long toolRevision;
    private (string Target, long Sequence, long Revision, ChatToolGroup[] Groups, HashSet<string> Enabled)? toolCatalog;

    private Task EmitToolsAsync(ChatToolGroup[] groups, HashSet<string> enabled, long revision, bool failed,
        OpenAiChatConfiguration config)
    {
        List<object> items = [];
        if (!failed)
            foreach (var group in groups)
                items.Add(new
                {
                    id = group.Id, tokens = group.Tools.Sum(t => t.Tokens), unavailable = group.Unavailable,
                    tools = group.Tools.Select(t => new { name = t.Name, description = t.Description, tokens = t.Tokens }).ToArray()
                });
        return EmitAsync(new
        {
            type = "session_tools", connectionId = Id, conversationId, seq, revision, failed, groups = items,
            enabledGroups = failed ? Array.Empty<string>() : groups.Where(g => enabled.Contains(g.Id)).Select(g => g.Id).ToArray(),
            // Android SessionToolCatalog.build: the tool-use preamble the provider charges once
            // per request that carries tools. Group and tool figures exclude it.
            toolSetTokens = failed ? 0 : AnthropicEnvelope.ToolSetOverheadTokens(config.ApiModel)
        });
    }

    private async Task SessionToolsAsync(JsonElement command, OpenAiChatConfiguration config)
    {
        long revision = Number(command, "revision");
        if (Text(command, "type") == "session_tool_toggle")
        {
            string? id = Text(command, "toolGroup");
            // WebUiSessionToolsController.toggle: a reply answers the catalog revision it edits,
            // and only a carried group may be switched.
            if (toolCatalog is not { } catalog || catalog.Target != Target || catalog.Sequence != seq ||
                catalog.Revision != revision || catalog.Revision != toolRevision ||
                catalog.Groups.FirstOrDefault(g => g.Id == id) is not { } group || group.Unavailable is not null)
                return;
            bool enabled = Flag(command, "enabled");
            await runtime.SetChatToolGroupAsync(Target, group.Id, enabled);
            var next = new HashSet<string>(catalog.Enabled, StringComparer.Ordinal);
            if (enabled) next.Add(group.Id); else next.Remove(group.Id);
            toolCatalog = catalog with { Enabled = next };
            await EmitToolsAsync(catalog.Groups, next, revision, false, config);
            return;
        }
        if (revision <= toolRevision) return;
        toolRevision = revision;
        ChatToolGroup[] groups = [];
        bool failed = false;
        try { groups = runtime.ChatTools(Target, config); }
        catch (Exception e) when (e is not OperationCanceledException) { failed = true; }
        HashSet<string> enabledGroups = failed ? [] : groups.Where(g => g.CatalogEnabled).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        toolCatalog = failed ? null : (Target, seq, revision, groups, enabledGroups);
        await EmitToolsAsync(groups, enabledGroups, revision, failed, config);
    }
}
