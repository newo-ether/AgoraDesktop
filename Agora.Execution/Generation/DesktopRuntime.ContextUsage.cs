using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ContextPart(string Key, int Tokens)
{
    public string Label => ContextUsage.CompactLabel(Tokens);
}

public sealed record ContextUsage(int TokenBudget, int SystemTokens, int ToolTokens, int MessageTokens,
    int CompactThresholdPercent, bool CompactEnabled)
{
    public IReadOnlyList<ContextImageEstimate> ImageEstimates { get; init; } = [];
    public bool HasHeuristicImages => ImageEstimates.Any(image => image.Basis == ImageEstimateBasis.Heuristic);
    public bool HasMissingImageDimensions => ImageEstimates.Any(image => image.Basis == ImageEstimateBasis.MissingDimensions);
    public bool HasUnavailableImages => ImageEstimates.Any(image => image.Unavailable);
    // Consecutive estimates are value snapshots. Rebuilding the same image details
    // on another projection must not invalidate otherwise identical context usage.
    public bool Equals(ContextUsage? other) => ReferenceEquals(this, other) || other is not null &&
        TokenBudget == other.TokenBudget && SystemTokens == other.SystemTokens && ToolTokens == other.ToolTokens &&
        MessageTokens == other.MessageTokens && CompactThresholdPercent == other.CompactThresholdPercent &&
        CompactEnabled == other.CompactEnabled && ImageEstimates.SequenceEqual(other.ImageEstimates);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HashCode.Combine(TokenBudget, SystemTokens, ToolTokens, MessageTokens, CompactThresholdPercent, CompactEnabled));
        foreach (var image in ImageEstimates) hash.Add(image);
        return hash.ToHashCode();
    }

    public long EstimatedTokens => (long)SystemTokens + ToolTokens + MessageTokens;
    public bool OverCompactThreshold => EstimatedTokens >= ((long)TokenBudget * CompactThresholdPercent + 99) / 100;
    public double Fraction => Math.Clamp((double)EstimatedTokens / TokenBudget, 0, 1);
    public string UsageLabel => "~" + CompactLabel(EstimatedTokens) + " / " + CompactLabel(TokenBudget) + " tokens";
    public string PercentLabel => Math.Floor((double)EstimatedTokens * 100 / TokenBudget + .5).ToString(CultureInfo.InvariantCulture) + "%";
    public IReadOnlyList<ContextPart> Parts
    {
        get
        {
            int reserved = CompactEnabled ? TokenBudget - (int)(((long)TokenBudget * CompactThresholdPercent + 99) / 100) : 0;
            var parts = new List<ContextPart> { new("system", SystemTokens), new("tools", ToolTokens), new("messages", MessageTokens),
                new("free", (int)Math.Max(0, TokenBudget - Math.Min(TokenBudget, EstimatedTokens) - reserved)) };
            if (CompactEnabled) parts.Add(new("reserved", reserved));
            return parts.AsReadOnly();
        }
    }

    public static string CompactLabel(long tokens)
    {
        tokens = Math.Max(0, tokens);
        long unit = tokens >= 1048576 ? 1048576 : tokens > 1000 ? 1024 : 1;
        if (unit == 1) return tokens.ToString(CultureInfo.InvariantCulture);
        long tenths = (tokens * 10 + unit / 2) / unit;
        return (tenths / 10).ToString(CultureInfo.InvariantCulture) + (tenths % 10 == 0 ? "" : "." + tenths % 10) + (unit == 1024 ? "K" : "M");
    }
}

public sealed partial class DesktopRuntime
{
    public async Task<IReadOnlySet<string>> RetainedContextMessageIdsAsync(string conversationId, OpenAiChatConfiguration configuration, CancellationToken token = default)
    {
        var graph = Store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : SelectedMessages(graph).LastOrDefault();
        if (tail is null) return new HashSet<string>(StringComparer.Ordinal);
        return await OpenAiChatContext.RetainedMessageIdsAsync(graph!, tail.Id, ResolveInstructions(configuration, conversationId),
            Tools(conversationId, configuration).PricingDefinitions(configuration), token).ConfigureAwait(false);
    }

    // Price the same projected messages and tool definitions without contacting a Provider.
    public async Task<ContextUsage> EstimateContextAsync(string conversationId, OpenAiChatConfiguration configuration,
        CancellationToken token = default, DurableGraphSnapshot? graph = null)
    {
        var settings = Settings.Read().Element;
        var resolved = ResolveInstructions(configuration, conversationId);
        // Display already holds the live graph in memory; only price the durable
        // snapshot when no caller-owned graph was supplied.
        graph ??= Store.ReadSnapshot(conversationId);
        var tail = graph is null ? null : SelectedMessages(graph).LastOrDefault();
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
        var definitions = Tools(conversationId, configuration).PricingDefinitions(configuration);
        var estimate = ContextTokenEstimate.Measure(payload, definitions, resolved.ApiModel, resolved.InitialUserPrompt != null);
        return new ContextUsage(resolved.RequestTokenBudget!.Value, estimate.System, estimate.Tools, estimate.Messages,
            SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting)
            { ImageEstimates = estimate.Images };
    }

    // Zero-usage projection for the not-yet-priced case (no model selected), so the
    // context ring stays clickable and its menu can still explain the budget.
    public ContextUsage EmptyContextUsage()
    {
        var settings = Settings.Read().Element;
        return new ContextUsage(EffectiveContextWindow(null), 0, 0, 0,
            SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting);
    }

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
