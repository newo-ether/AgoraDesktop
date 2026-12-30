using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using static Agora.Execution.StoredToolPayload;

namespace Agora.Execution;

internal static class SubagentResults
{
    internal sealed record AgentResult(string Id, string Status, string Text, string? ErrorText = null, string? ErrorCode = null);

    private static AgentResult? CompletionOf(StoredConversation chat)
    {
        if (Field(chat, "subagentResultJson") is not { } raw) return null;
        try { return JsonSerializer.Deserialize<AgentResult>(raw, ToolJson); }
        catch (JsonException) { return null; }
    }

    public static SubagentSummary[] AgentSummaries(string parent, IEnumerable<StoredConversation> conversations,
        IReadOnlySet<string> running) => conversations.Where(c => SqliteConversationStore.AgentParent(c) == parent)
        .Select(chat =>
        {
            var status = running.Contains(chat.Id) ? "running" : Field(chat, "subagentResultStatus") ?? "idle";
            var result = status == "failed" ? CompletionOf(chat) : null;
            return new SubagentSummary(chat.Id, chat.Title, chat.ModelId, parent, status, result?.ErrorText, result?.ErrorCode);
        }).ToArray();

    internal static Dictionary<string, AgentResult> PendingResults(IEnumerable<StoredConversation> children, IReadOnlySet<string> busy)
    {
        var results = new Dictionary<string, AgentResult>();
        foreach (var child in children)
            if (!busy.Contains(child.Id) && CompletionOf(child) is { } result && result.Id == Field(child, "subagentResultId")
                && result.Id != Field(child, "subagentDeliveredResultId")) results[child.Id] = result;
        return results;
    }

    internal static JsonObjectPayload Delivery(string child, AgentResult result, string title)
    {
        var text = "Subagent results:\n" + JsonSerializer.Serialize(new
            { agent_id = child, result.Status, result.Text, error = result.ErrorText, error_code = result.ErrorCode }, ToolJson);
        // Android SubagentCompletionQueueDelivery: the snapshot rides on the exact
        // completion receipt so the bubble never reads a status authority.
        var source = MessageSource.Encode(new MessageSource(MessageSource.SubagentKind,
            SubagentResults: new Dictionary<string, string> { [child] = result.Id },
            SubagentResult: new MessageSourceSubagentResult(title, result.Status, result.ErrorText, result.ErrorCode)))!;
        return new JsonObjectPayload(new JsonObject { ["text"] = text, ["source"] = source,
            ["subagentReceipts"] = new JsonObject { [child] = result.Id } }.ToJsonString());
    }
}
