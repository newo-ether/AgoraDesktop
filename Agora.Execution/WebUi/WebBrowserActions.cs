using static Agora.Execution.WebBrowserJson;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class WebBrowserActions(DesktopRuntime runtime)
{
    private sealed record Approval(long RequestId, long Sequence, string Challenge);
    private Approval? approval;

    internal object Interactions(WebBrowserView view)
    {
        var seq = view.Sequence;
        var items = new List<object>();
        if (runtime.ShellConfirmation.Pending is { } pending && pending.ConversationId == view.Target)
        {
            if (approval == null || approval.RequestId != pending.Id || approval.Sequence != seq)
                approval = new Approval(pending.Id, seq, Guid.NewGuid().ToString("N"));
            items.Add(new { kind = "shell", id = approval.Challenge, pending.Server, pending.Summary });
        }
        else approval = null;
        foreach (var request in runtime.Questions.Requests.Where(r => r.ConversationId == view.Target))
            items.AddRange(request.Questions.Select((question, i) => new
            {
                kind = "question", id = request.Id + ":" + i, question.Question, question.Options, question.AllowMultiple,
                blocking = request.Blocking
            }));
        return new { type = "interactions", conversationId = view.ConversationId, seq, actionId = view.ActionId, items };
    }

    // WebUiSync: every submitted answer must name a waiting question of this conversation
    // and satisfy its options; one bad entry discards the whole submission.
    private async Task SubmitQuestionsAsync(string target, JsonElement answers)
    {
        if (answers.ValueKind != JsonValueKind.Object || !answers.EnumerateObject().Any()) return;
        var visible = runtime.Questions.Requests.Where(request => request.ConversationId == target).ToArray();
        var parsed = new Dictionary<string, UserAnswer>(StringComparer.Ordinal);
        foreach (var property in answers.EnumerateObject())
        {
            UserQuestion? question = null;
            bool allowMultiple = false;
            foreach (var request in visible)
                for (int index = 0; index < request.Questions.Count; index++)
                    if (request.Id + ":" + index == property.Name)
                        (question, allowMultiple) = (request.Questions[index], request.Questions[index].AllowMultiple);
            if (question is null || property.Value.ValueKind != JsonValueKind.Object) return;
            var choices = Value(property.Value, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.EnumerateArray().Any(choice => choice.ValueKind != JsonValueKind.String))
                return;
            var picked = choices.EnumerateArray().Select(choice => choice.GetString()!).ToArray();
            if (picked.Distinct(StringComparer.Ordinal).Count() != picked.Length ||
                picked.Any(choice => !question.Options.Contains(choice, StringComparer.Ordinal)) ||
                !allowMultiple && picked.Length > 1) return;
            parsed[property.Name] = new UserAnswer(picked, Text(property.Value, "text"), Flag(property.Value, "answered"));
        }
        foreach (var request in visible)
        {
            var ids = Enumerable.Range(0, request.Questions.Count).Select(index => request.Id + ":" + index).ToArray();
            if (!ids.All(parsed.ContainsKey)) continue;
            await runtime.Questions.SubmitAsync(request.Id, ids.Select(id => parsed[id]).ToArray());
        }
    }

    internal async Task<object?> ExecuteAsync(WebBrowserView view, BrowserMessageFeed feed, JsonElement command,
        OpenAiChatConfiguration? configuration, DurableGraphSnapshot? graph)
    {
        var token = view.Token;
        switch (Text(command, "type"))
        {
            case "system_prompt":
                await runtime.SetConversationSystemPromptAsync(view.Target, Text(command, "value"), token);
                break;
            case "advanced":
                var parameters = GenerationParameters.Read(Value(command, "parameters"));
                parameters.Validate();
                await runtime.SetGenerationParametersAsync(view.Target, parameters, token);
                break;
            case "compact" when view.ConversationId != null:
                var options = runtime.ReadContextOptions();
                var config = runtime.CompactConfiguration(configuration ?? throw new InvalidOperationException(),
                    Text(command, "modelId"), options.PreserveSystemPrompt);
                if (await runtime.CompactAsync(view.Target, config, checked((int)Number(command, "retainCount")),
                    Text(command, "text") ?? options.Prompt, options.PreserveSystemPrompt, token) is null)
                    return new { type = "snackbar", message = "No history to compact or conversation busy." };
                break;
            case "recompact" when view.ConversationId != null:
                string row = Text(command, "messageId") ?? throw new InvalidOperationException();
                if (!row.StartsWith("compact_", StringComparison.Ordinal) ||
                    graph == null ||
                    DesktopRuntime.SelectedMessages(graph).SingleOrDefault(message => message.Id == row) is not { } target ||
                    !feed.MatchesCompact(target)) throw new InvalidOperationException();
                var defaults = runtime.ReadContextOptions();
                var chosen = runtime.CompactConfiguration(configuration ?? throw new InvalidOperationException(),
                    defaults.Model, defaults.PreserveSystemPrompt);
                if (await runtime.CompactAsync(view.Target, chosen, defaults.RetainCount, defaults.Prompt, defaults.PreserveSystemPrompt,
                    token, expectedReplacement: target) is null)
                    return new { type = "snackbar", message = "Unable to recompact this message." };
                break;
            case "question_submit":
                await SubmitQuestionsAsync(view.Target, Value(command, "answers"));
                break;
            case "question_skip":
                if (Text(command, "requestId") is { } skipped && runtime.Questions.Requests
                    .FirstOrDefault(request => request.ConversationId == view.Target &&
                        request.Questions.Select((_, i) => request.Id + ":" + i).Contains(skipped)) is { } dropped)
                    await runtime.Questions.SubmitAsync(dropped.Id,
                        dropped.Questions.Select(_ => new UserAnswer([], null, false)).ToArray());
                break;
            case "shell_decision":
                if (runtime.ShellConfirmation.Pending is { } pending && pending.ConversationId == view.Target &&
                    approval is { } prompt && prompt.Sequence == view.Sequence && prompt.RequestId == pending.Id &&
                    Text(command, "connectionId") == view.Id && Text(command, "conversationId") == view.Target &&
                    prompt.Challenge == Text(command, "requestId"))
                {
                    token.ThrowIfCancellationRequested();
                    // Remote decisions are scoped to the exact displayed command. A
                    // browser cannot grant ongoing authority to a local process.
                    runtime.ShellConfirmation.Resolve(pending.Id, Flag(command, "enabled"), trustServer: false);
                    approval = null;
                }
                break;
            default: throw new InvalidOperationException();
        }
        return null;
    }
}
