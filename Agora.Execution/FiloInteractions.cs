using System.Runtime.CompilerServices;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    // Shell sequence numbers are process-local. Reconnecting to a restarted
    // desktop must not grant an unrelated command with the same number.
    private readonly ConditionalWeakTable<ShellConfirmation, string> approvals = new();

    private sealed record Prompt(string Id, string TurnId, ShellConfirmation? Shell, UserQuestionSet? Set)
    {
        public object Describe()
        {
            if (Shell is { } command)
                return new { Id, TurnId, command.ApprovalTool,
                    approval = command.ApprovalTool?.Name is "file_write" or "file_edit" or "file_multi_edit"
                        ? "fileChange" : "commandExecution",
                    questions = new[] { new { id = "decision", header = command.Server, question = command.Summary } } };
            return new { Id, TurnId, async = !Set!.Blocking, questions = Set.Questions.Select((item, i) => new
            {
                id = $"q{i}", item.Question, item.AllowMultiple, options = item.Options.Select(label => new { label })
            }) };
        }
    }

    private Prompt? PendingPrompt(string id, string? turn)
    {
        if (turn != null && runtime.ShellConfirmation.Pending is { } shell && shell.ConversationId == id)
            return new(approvals.GetValue(shell, _ => Guid.NewGuid().ToString("N")), turn, shell, null);
        var set = runtime.Questions.Requests.Where(r => r.ConversationId == id && !r.Delivering &&
            (!r.Blocking || turn != null)).OrderByDescending(r => r.Blocking).FirstOrDefault();
        return set == null ? null : new(set.Id, set.Blocking ? turn! : "ask-" + set.Id, null, set);
    }

    private async Task<object> AnswerAsync(DurableGraphSnapshot graph, JsonElement command)
    {
        var prompt = PendingPrompt(graph.Conversation.Id, graph.Runs.LastOrDefault(r => r.IsLive)?.Id);
        if (prompt == null || prompt.Id != Text(command, "requestId") || prompt.TurnId != Text(command, "turnId"))
            throw new InvalidOperationException();
        var answers = command.GetProperty("answers");
        if (answers.ValueKind != JsonValueKind.Object ||
            answers.EnumerateObject().Count() != (prompt.Set?.Questions.Count ?? 1)) throw new InvalidOperationException();
        if (prompt.Shell is { } shell)
        {
            var decisions = answers.GetProperty("decision");
            if (decisions.GetArrayLength() != 1 || decisions[0].GetString() is not ("allow-once" or "deny") ||
                !runtime.ShellConfirmation.Resolve(shell.Id, decisions[0].GetString() == "allow-once", trustServer: false))
                throw new InvalidOperationException();
        }
        else
        {
            var set = prompt.Set!;
            var parsed = set.Questions.Select((item, i) =>
            {
                var values = answers.GetProperty($"q{i}").EnumerateArray().Select(e => e.GetString()!).ToArray();
                if (values.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException();
                var choices = values.Where(v => item.Options.Contains(v)).ToArray();
                var text = values.Where(v => !item.Options.Contains(v)).SingleOrDefault();
                return new UserAnswer(choices, text, values.Length > 0);
            }).ToArray();
            if (!await runtime.Questions.SubmitAsync(set.Id, parsed)) throw new InvalidOperationException();
        }
        return new { accepted = true };
    }
}
