using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Reading(string Revision, long Captured, ContextUsage? Usage);
    private readonly ConcurrentDictionary<string, Reading> usage = new();

    private async Task<ContextUsage?> EstimateAsync(DurableGraphSnapshot graph, OpenAiChatConfiguration? config,
        bool generating, CancellationToken token)
    {
        if (config == null) return null;
        var chat = graph.Conversation;
        var cached = usage.GetValueOrDefault(chat.Id);
        // Follow the native conversation UI. During a turn keep the last
        // estimate, and re-price the committed selection once the turn settles.
        if (generating && cached != null) return cached.Usage;
        var revision = $"{chat.DataChangedAt}/{config.Model}/{graph.Messages.Count}/{graph.Runs.LastOrDefault()?.Id}";
        if (cached?.Revision == revision && Environment.TickCount64 - cached.Captured < 30000) return cached.Usage;
        ContextUsage? sample = null;
        try
        {
            sample = await runtime.EstimateContextAsync(chat.Id, config, token, graph);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A missing historical media file can fail estimation independently of chat access.
        }
        if (usage.Count >= 32 && cached == null) usage.Clear();
        usage[chat.Id] = new(revision, Environment.TickCount64, sample);
        return sample;
    }

    private object[] Statuses(IEnumerable<RemoteSessionHead> sessions, CancellationToken token)
    {
        var running = runtime.ReadGeneratingConversations();
        return sessions.Select(session =>
        {
            token.ThrowIfCancellationRequested();
            var (chat, active, completed) = session;
            var prompt = PendingPrompt(chat.Id, active);
            return (object)new
            {
                chat.Id, status = active != null || running.Contains(chat.Id) ? "active" : "idle",
                activeTurnId = active, completedTurnId = completed, hasUnreadTurn = chat.HasUnreadGeneration,
                requestId = prompt?.Id, approval = prompt?.Shell != null
            };
        }).ToArray();
    }

    // Deferred requests may belong to older conversations or an agent outside the first
    // catalog page. Enumerate in-memory owners first. Idle monitoring does no database work.
    private object[] PendingInteractions(CancellationToken token)
    {
        var owners = runtime.Questions.Requests.Where(r => !r.Delivering)
            .Select(r => r.ConversationId).ToHashSet(StringComparer.Ordinal);
        if (runtime.ShellConfirmation.Pending is { } shell) owners.Add(shell.ConversationId);
        if (owners.Count == 0) return [];
        var result = new List<object>();
        foreach (var (chat, active, _) in runtime.ReadRemoteSessions(token, ids: owners))
        {
            token.ThrowIfCancellationRequested();
            if (PendingPrompt(chat.Id, active) is { } prompt)
                result.Add(new { chat.Id, requestId = prompt.Id, approval = prompt.Shell != null });
        }
        return result.ToArray();
    }

    private object QueryStatuses(JsonElement command, CancellationToken token)
    {
        var ids = command.GetProperty("ids").EnumerateArray().Select(i => i.GetString()).ToArray();
        if (ids.Length is < 1 or > 12 || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException();
        var rows = runtime.ReadRemoteSessions(token, ids: ids.Select(id => id!).ToHashSet(StringComparer.Ordinal));
        return new { statuses = Statuses(rows, token) };
    }

    private object[] Agents(string id) =>
        runtime.Store.ReadAgents(id).Take(256).Select(c => (object)new
        {
            c.Id, name = c.Title.Length <= 192 ? c.Title : c.Title[..(char.IsHighSurrogate(c.Title[191]) ? 191 : 192)]
        }).ToArray();
}
