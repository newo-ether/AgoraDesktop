using System.Text.Json;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private Task DisplayAsync()
    {
        var appearance = runtime.ReadAppearanceOptions();
        return EmitAsync(new
        {
            type = "display", toolCallDisplayMode = appearance.ToolDisplay,
            thinkingSegmentDisplayMode = appearance.ThinkingDisplay, autoExpandActiveGroup = appearance.AutoExpand,
            appearance.AutoWrapCodeBlocks, blurEffectsEnabled = appearance.Blur, appearance.ReduceMotion,
            appearance.StickToBottom, subagentCapsuleDisplayMode = runtime.GroupSubagents ? "grouped" : "individual",
            liveThinking = new { seconds = "Thinking for %1$d s…", minutes = "Thinking for %1$d min %2$d s…",
                hours = "Thinking for %1$d h %2$d min %3$d s…" }
        });
    }

    private Task CatalogAsync()
    {
        var rows = runtime.Store.ReadConversations();
        var running = runtime.ReadGeneratingConversations();
        return EmitAsync(new
        {
            type = "conversations", limit = listLimit, hasMore = rows.Count > listLimit,
            items = rows.Take(listLimit).Select(row => new
            {
                row.Id, row.Title, generating = running.Contains(row.Id), unread = row.HasUnreadGeneration,
                isPinned = Value(row.Payload.Element, "isPinned").ValueKind == JsonValueKind.True
            })
        });
    }

    private HashSet<string> activeChildren = [];
    private Func<ComposerDraft, Task>? emitComposer;

    private async Task RefreshAsync()
    {
        var graph = conversationId == null ? null : runtime.Store.ReadSnapshot(conversationId);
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
        var queue = graph == null ? [] : await runtime.Host.OpenConversation(Target).ReadQueueAsync();
        bool stopping = graph?.Runs.Any(run => run.StopRequestedAt != null && run.EndedAt == null) == true;
        bool modelValid = config != null;
        var modelId = models.Selected?.Reference.Prefixed ?? "";
        var choices = models.Choices.ToDictionary(choice => choice.Reference.Prefixed, choice => choice.Label);
        var controls = Controls(config);
        var advanced = Advanced();
        var compact = Compact(models, graph);
        var systemPrompt = SystemPrompt(graph);
        // A draft revision changes neither graph nor controls. Reuse the last projected
        // state and only read this browser owner's draft when updating the composer.
        emitComposer = draft => EmitAsync(new
        {
            type = "composer", conversationId, seq, phase = "IDLE", acceptedVersion, draft.Text, editRevision, actionId,
            modelValid, generating, stopping, modelId, models = choices, queue, attachments = draft.Attachments.Select(Attachment),
            controls, advanced, compact, systemPrompt, newChatSync = BrowserSyncChoice(draft), sandboxAttachments = false
        });
        await emitComposer(runtime.ReadComposerDraft(Owner));
        if (graph != null)
        {
            await EmitAsync(new { type = "path", conversationId, seq, generating, messages = PathEntries(graph) });
            await BodiesAsync(graph);
            if (!generating && graph.Conversation.HasUnreadGeneration) runtime.Store.MarkGenerationRead(graph.Conversation);
        }
        var plan = DesktopRuntime.ReadPlan(graph?.Conversation);
        await EmitAsync(new { type = "todo", conversationId, seq, items = plan.Todos, plan.Goal });
        var agents = graph == null ? [] : runtime.Store.ReadAgents(Target);
        Volatile.Write(ref activeChildren, agents.Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal));
        await EmitAsync(new
        {
            type = "subagents", conversationId, seq,
            parentConversationId = graph == null ? null : SqliteConversationStore.AgentParent(graph.Conversation),
            items = graph == null ? [] : DesktopRuntime.AgentSummaries(Target, agents, running)
        });
        await InteractionsAsync();
        if (!generating || contextTarget != Target) await ContextAsync(config);
    }

    private string? contextTarget;
    private async Task ContextAsync(OpenAiChatConfiguration? config)
    {
        contextTarget = Target;
        var usage = runtime.EmptyContextUsage();
        bool failed = false;
        try
        {
            if (config != null && conversationId != null) usage = await runtime.EstimateContextAsync(Target, config, token);
        }
        catch (Exception e) when (e is not OperationCanceledException) { failed = true; }
        await EmitAsync(new
        {
            type = "context", conversationId, seq, usage.TokenBudget, budgetLabel = ContextUsage.CompactLabel(usage.TokenBudget),
            usage.EstimatedTokens, estimatedLabel = ContextUsage.CompactLabel(usage.EstimatedTokens), usage.Parts,
            usage.CompactThresholdPercent, usage.CompactEnabled, usage.OverCompactThreshold, failed
        });
    }

    private object Controls(OpenAiChatConfiguration? config)
    {
        var selected = runtime.ReadChatThinking(Target);
        var capabilities = config?.ControlsFor(selected) ?? ModelControls.Unavailable;
        var thinking = config?.DisplayThinking(selected) ?? new DesktopThinkingOptions(Enabled: false);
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
            serviceTiers = DesktopThinkingOptions.ServiceTiers, displayedServiceTier = thinking.ServiceTier,
            openAiServiceTierAvailable = capabilities.ServiceTier, openAiServiceTierEnabled = thinking.ServiceTierEnabled,
            isGemini = config?.Protocol == ProviderProtocol.Gemini,
            googleSearchEnabled = runtime.ChatSwitch(Target, "googleSearchEnabled"),
            codeExecutionEnabled = runtime.ChatSwitch(Target, "codeExecutionEnabled"),
            webSearchEnabled = runtime.ChatSwitch(Target, "webSearchEnabled"), webSearchAvailable = runtime.WebSearchEnabled,
            openAiWebSearchEnabled = runtime.ChatSwitch(Target, "openAiWebSearchEnabled"),
            openAiWebSearchAvailable = config?.ResponsesApi == true || config?.SupportsDeepSeekSearch == true && thinking.Enabled,
            shellAvailable = runtime.ShellEnabled, shellEnabled = runtime.ChatSwitch(Target, "shellEnabled")
        };
    }

    private async Task SessionToolsAsync(JsonElement command, OpenAiChatConfiguration config)
    {
        var groups = runtime.ChatTools(Target, config);
        if (Text(command, "type") == "session_tool_toggle")
        {
            var group = groups.Single(g => g.Id == Text(command, "toolGroup"));
            await runtime.SetChatToolGroupAsync(Target, group.Id, Flag(command, "enabled"));
            groups = runtime.ChatTools(Target, config);
        }
        await EmitAsync(new
        {
            type = "session_tools", connectionId = Id, conversationId, seq, revision = Number(command, "revision"),
            groups = groups.Select(g => new { g.Id, tokens = g.Tools.Sum(t => t.Tokens), g.Tools }),
            enabledGroups = groups.Where(g => g.Enabled).Select(g => g.Id),
            toolSetTokens = groups.Where(g => g.Enabled).SelectMany(g => g.Tools).Sum(t => t.Tokens)
        });
    }
}
