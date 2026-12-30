using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private readonly FiloContextSamples usage = new();

    private Task<ContextUsage?> EstimateAsync(ChatPath path, OpenAiChatConfiguration? config,
        bool generating, CancellationToken token, long request)
    {
        var graph = path.Graph;
        var id = graph.Conversation.Id;
        var scope = config == null ? null : FiloContextScope.Capture(path, config, generating, runtime.Settings.Read());
        return usage.ReadAsync(id, request, scope, () => runtime.EstimateContextAsync(id, config!, token, graph), token);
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
                activeTurnId = active, completedTurnId = completed, silentCompletion = session.SilentCompletion,
                hasUnreadTurn = chat.HasUnreadGeneration,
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
