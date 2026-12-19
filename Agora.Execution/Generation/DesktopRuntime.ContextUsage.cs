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
        var system = payload.GetProperty("messages").EnumerateArray().Where(item => item.GetProperty("role").GetString() == "system").ToArray();
        var transcript = payload.GetProperty("messages").EnumerateArray().Where(item => item.GetProperty("role").GetString() != "system").ToArray();
        int Count(IEnumerable<JsonElement> rows) => ContextTokenEstimate.CountRequest(JsonSerializer.SerializeToElement(new { messages = rows }));
        var definitions = JsonSerializer.SerializeToElement(Tools(conversationId, configuration).Definitions());
        int total = ContextTokenEstimate.CountRequest(payload, definitions), systemCost = Count(system), messageCost = Count(transcript);
        int toolCost = Math.Max(0, total - systemCost - messageCost);
        if (systemCost + (long)messageCost > total) messageCost = Math.Max(0, total - systemCost);
        return new ContextUsage(ContextBudgetFor(conversationId), systemCost, toolCost, messageCost,
            SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting);
    }

    // Zero-usage projection for the not-yet-priced case (no model selected), so the
    // context ring stays clickable and its menu can still explain the budget.
    public ContextUsage EmptyContextUsage()
    {
        var settings = Settings.Read().Element;
        return new ContextUsage(ContextBudgetFor(null), 0, 0, 0,
            SettingInt(settings, "contextCompactThresholdPercent", 90, 50, 100), CompactEnabledByDefaultOrSetting);
    }
}
