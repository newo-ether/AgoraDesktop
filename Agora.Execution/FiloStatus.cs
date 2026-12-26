using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Reading(string Revision, long Captured, long? Tokens);
    private readonly ConcurrentDictionary<string, Reading> usage = new();

    private async Task<long?> EstimateAsync(DurableGraphSnapshot graph, OpenAiChatConfiguration? config,
        bool generating, CancellationToken token)
    {
        if (config == null) return null;
        var chat = graph.Conversation;
        var cached = usage.GetValueOrDefault(chat.Id);
        // Follow the native conversation UI. During a turn keep the last
        // estimate, and re-price the committed selection once the turn settles.
        if (generating && cached != null) return cached.Tokens;
        var revision = $"{chat.DataChangedAt}/{config.Model}/{graph.Messages.Count}/{graph.Runs.LastOrDefault()?.Id}";
        if (cached?.Revision == revision && Environment.TickCount64 - cached.Captured < 30000) return cached.Tokens;
        long? tokens = null;
        try
        {
            var result = await runtime.EstimateContextAsync(chat.Id, config, token, graph);
            tokens = Math.Min(int.MaxValue, result.EstimatedTokens);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A missing historical media file can fail estimation independently of chat access.
        }
        if (usage.Count >= 32 && cached == null) usage.Clear();
        usage[chat.Id] = new(revision, Environment.TickCount64, tokens);
        return tokens;
    }

    private object[] Statuses(IEnumerable<StoredConversation> chats)
    {
        var running = runtime.ReadGeneratingConversations();
        return chats.Select(chat =>
        {
            var (active, completed) = runtime.Store.ReadRunHeads(chat.Id);
            var prompt = PendingPrompt(chat.Id, active);
            return (object)new
            {
                chat.Id, status = active != null || running.Contains(chat.Id) ? "active" : "idle",
                activeTurnId = active, completedTurnId = completed, hasUnreadTurn = chat.HasUnreadGeneration,
                requestId = prompt?.Id, approval = prompt?.Shell != null
            };
        }).ToArray();
    }

    private object QueryStatuses(JsonElement command)
    {
        var ids = command.GetProperty("ids").EnumerateArray().Select(i => i.GetString()).ToArray();
        if (ids.Length is < 1 or > 12 || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException();
        var rows = runtime.ReadChatCatalog().Where(c => ids.Contains(c.Id));
        return new { statuses = Statuses(rows) };
    }

    private object[] Agents(string id) =>
        runtime.Store.ReadAgents(id).Take(256).Select(c => (object)new
        {
            c.Id, name = c.Title.Length <= 192 ? c.Title : c.Title[..(char.IsHighSurrogate(c.Title[191]) ? 191 : 192)]
        }).ToArray();
}
