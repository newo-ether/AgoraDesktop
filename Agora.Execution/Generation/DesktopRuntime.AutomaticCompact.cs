using System.Text.Json;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private bool CompactEnabledByDefaultOrSetting => ReadSwitch("contextCompactEnabled", true);

    public OpenAiChatConfiguration CompactConfiguration(OpenAiChatConfiguration conversation, string? model, bool preserve)
    {
        if (preserve || string.IsNullOrWhiteSpace(model) || model == conversation.Model) return conversation;
        // A model selected from another provider must use that provider's endpoint and credentials.
        return ReadChatModels(model).Configuration ?? throw new InvalidOperationException("Select an available model");
    }

    private int? CompactInputCapacity(OpenAiChatConfiguration config)
    {
        if (config.CatalogProvider is null) return null;
        var root = ProviderRoot();
        var current = Providers(root).FirstOrDefault(candidate => candidate.Name == config.CatalogProvider);
        return current == null ? null : ModelCapacity.AvailableInput(root, current, config);
    }

    private async Task<PreparedGuidance?> PrepareAutomaticCompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        string? boundaryMessageId = null, bool allowLiveRun = false)
    {
        if (!CompactEnabledByDefaultOrSetting) return null;
        var graph = Store.ReadSnapshot(conversationId);
        if (graph is null) return null;
        var selected = boundaryMessageId is null ? SelectedMessages(graph) : ChatPath.Ancestors(graph, boundaryMessageId);
        if (selected.Count == 0) return null;
        var settings = Settings.Read().Element;
        int threshold = SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100);
        int retain = SettingInt(settings, "contextCompactRetainCount", DesktopContextOptions.DefaultRetainCount, 0, int.MaxValue);
        var resolved = ResolveInstructions(configuration, conversationId);
        int budget = resolved.RequestTokenBudget!.Value;
        var messages = await OpenAiChatContext.CompileMessagesAsync(graph, selected[^1].Id, resolved,
            CancellationToken.None, accountPendingTools: true).ConfigureAwait(false);
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }),
            Tools(conversationId, configuration).PricingDefinitions(configuration), resolved.ApiModel, resolved.InitialUserPrompt != null);
        if (estimate.Total < (budget * (long)threshold + 99) / 100) return null;
        var prompt = GenerationPreferences.ReadCompactPrompt(settings);
        var model = settings.TryGetProperty("contextCompactModel", out var compactModel) && compactModel.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(compactModel.GetString()) ? compactModel.GetString()! : configuration.Model;
        var preserve = ReadSwitch("contextCompactPreserveSystemPrompt", true);
        var compact = CompactConfiguration(configuration, model, preserve);
        return await Compaction.PrepareAsync(conversationId, compact, retain, prompt,
            preserve, CancellationToken.None, automatic: true,
            boundaryMessageId: boundaryMessageId, allowLiveRun: allowLiveRun).ConfigureAwait(false);
    }

    private async Task PrepareAfterToolsAsync(ExecutionContext context, OpenAiChatConfiguration configuration, AgentToolRegistry? tools)
    {
        var id = context.Identity.ConversationId;
        var session = Host.OpenConversation(id);
        var source = Store.ReadChatMessage(id, context.ModelMessageId) ?? throw new InvalidDataException("Tool graph is missing.");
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
            var current = Store.ReadSnapshot(id)!;
            var parent = SelectedMessages(current).Last();
            return new DirectSendRequest(id, Agora.Storage.JsonObjectPayload.Empty, configuration.Model,
                parent.Id, parent.RunId, expectedSelections: current.MessageSelections, persistInput: false, touchConversation: false);
        }, next => generation.ExecuteAutomationAsync(next, configuration, tools)).ConfigureAwait(false);
    }

    private static int SettingInt(JsonElement settings, string name, int fallback, int minimum, int maximum) =>
        GenerationPreferences.SettingInt(settings, name, fallback, minimum, maximum);
}
