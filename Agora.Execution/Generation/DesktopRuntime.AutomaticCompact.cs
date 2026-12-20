using System.Text.Json;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private async Task<PreparedGuidance?> PrepareAutomaticCompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        string? boundaryMessageId = null, bool allowLiveRun = false)
    {
        if (!CompactEnabledByDefaultOrSetting) return null;
        var graph = Store.ReadSnapshot(conversationId);
        if (graph is null) return null;
        var selected = boundaryMessageId is null ? SelectedMessages(graph) : Ancestors(graph, boundaryMessageId);
        if (selected.Count == 0) return null;
        var settings = Settings.Read().Element;
        int budget = ContextBudgetFor(conversationId);
        int threshold = SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100);
        int retain = SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue);
        var resolved = ResolveInstructions(configuration, conversationId);
        var messages = await OpenAiChatContext.CompileMessagesAsync(graph, selected[^1].Id, resolved,
            CancellationToken.None, accountPendingTools: true).ConfigureAwait(false);
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }),
            Tools(conversationId, configuration).PricingDefinitions(configuration), resolved.ApiModel, resolved.InitialUserPrompt != null);
        if (estimate.Total < (budget * (long)threshold + 99) / 100) return null;
        var prompt = settings.TryGetProperty("contextCompactPrompt", out var custom) && custom.ValueKind == JsonValueKind.String
            ? custom.GetString()! : CompactDefaults.Prompt;
        var model = settings.TryGetProperty("contextCompactModel", out var compactModel) && compactModel.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(compactModel.GetString()) ? compactModel.GetString()! : configuration.Model;
        var preserve = ReadSwitch("contextCompactPreserveSystemPrompt", true);
        var compact = CompactConfiguration(configuration, model, preserve);
        return await PrepareCompactAsync(conversationId, compact, retain, prompt,
            preserve, CancellationToken.None, automatic: true,
            boundaryMessageId: boundaryMessageId, allowLiveRun: allowLiveRun).ConfigureAwait(false);
    }

    private async Task PrepareAfterToolsAsync(ExecutionContext context, OpenAiChatConfiguration configuration, AgentToolRegistry? tools)
    {
        var session = Host.OpenConversation(context.Identity.ConversationId);
        var graph = Store.ReadSnapshot(context.Identity.ConversationId) ?? throw new InvalidDataException("Tool graph is missing.");
        var model = graph.Messages.Single(value => value.Id == context.ModelMessageId);
        PreparedGuidance? compact;
        try
        {
            compact = await PrepareAutomaticCompactAsync(context.Identity.ConversationId, configuration,
                model.Id, allowLiveRun: true).ConfigureAwait(false);
        }
        catch
        {
            await session.BlockAutomaticGuidanceAsync(context).ConfigureAwait(false);
            throw;
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        await session.HandoffToolBoundaryAsync(context, compact, _ =>
        {
            var current = Store.ReadSnapshot(context.Identity.ConversationId)!;
            var parent = SelectedMessages(current).Last();
            return new DirectSendRequest(context.Identity.ConversationId, Agora.Storage.JsonObjectPayload.Empty, configuration.Model,
                parent.Id, parent.RunId, expectedSelections: current.MessageSelections, persistInput: false, touchConversation: false);
        }, next => generation.ExecuteAutomationAsync(next, configuration, tools)).ConfigureAwait(false);
    }

    private static int SettingInt(JsonElement settings, string name, int fallback, int minimum, int maximum)
    {
        if (!settings.TryGetProperty(name, out var value)) return fallback;
        if (!value.TryGetInt32(out var number) || number < minimum || number > maximum)
            throw new InvalidDataException("Invalid numeric setting: " + name);
        return number;
    }
}
