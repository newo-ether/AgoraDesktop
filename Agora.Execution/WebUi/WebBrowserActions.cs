using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    internal object Advanced()
    {
        var defaults = runtime.ReadGenerationDefaults();
        var overrides = runtime.ReadGenerationParameters(Target);
        // Android WebUiSync.kt: the editor shows and labels the normalized budget, so a legacy
        // logical-window value must never reach the sheet as it was stored.
        var shownOverrides = overrides with
        {
            ContextWindow = overrides.ContextWindow is { } stored ? GenerationParameters.NormalizeContext(stored) : null
        };
        var shownDefaults = defaults with
        {
            ContextWindow = defaults.ContextWindow is { } configured ? GenerationParameters.NormalizeContext(configured) : null
        };
        return new
        {
            overrides = shownOverrides, defaults = shownDefaults, contextPresets = GenerationParameters.ContextPresets,
            contextLabels = GenerationParameters.ContextPresets.Select(value => ContextUsage.CompactLabel(value)),
            contextOverrideLabel = shownOverrides.ContextWindow is { } context ? ContextUsage.CompactLabel(context) : null,
            contextDefaultLabel = ContextUsage.CompactLabel(GenerationParameters.NormalizeContext(shownDefaults.ContextWindow ?? 0)),
            maxTokensPresets = GenerationParameters.OutputPresets
        };
    }

    private object? Compact(ChatModelState models, DurableGraphSnapshot? graph)
    {
        if (conversationId == null) return null;
        var options = runtime.ReadContextOptions();
        string? model = options.PreserveSystemPrompt ? models.Configuration?.Model : options.Model ?? models.Configuration?.Model;
        bool compacting = graph != null && IsCompacting(graph);
        return new { modelId = model, options.Prompt, options.RetainCount, compacting,
            preserveContext = options.PreserveSystemPrompt };
    }

    internal static bool IsCompacting(DurableGraphSnapshot graph) =>
        DesktopRuntime.SelectedMessages(graph).Any(row => row.Id.StartsWith("compact_", StringComparison.Ordinal) &&
            Live(row) && graph.Runs.Any(run => run.IsLive && run.Id == row.RunId));

    private object SystemPrompt(DurableGraphSnapshot? graph) => new
    {
        selectedId = graph == null ? runtime.ReadConversationSystemPromptId(Target) : Text(graph.Conversation.Payload.Element, "systemPromptId"),
        activeId = Text(runtime.Settings.Read().Element, "activeSystemPromptId"),
        items = runtime.ReadSystemPrompts().Select(prompt => new { prompt.Id, prompt.Title })
    };

    private void InteractionChanged() => Invalidate(Invalidation.Interactions);

    private sealed record Approval(long RequestId, long Sequence, string Challenge);
    private Approval? approval;

    private Task InteractionsAsync()
    {
        var items = new List<object>();
        if (runtime.ShellConfirmation.Pending is { } pending && pending.ConversationId == Target)
        {
            if (approval == null || approval.RequestId != pending.Id || approval.Sequence != seq)
                approval = new Approval(pending.Id, seq, Guid.NewGuid().ToString("N"));
            items.Add(new { kind = "shell", id = approval.Challenge, pending.Server, pending.Summary });
        }
        else approval = null;
        foreach (var request in runtime.Questions.Requests.Where(r => r.ConversationId == Target))
            items.AddRange(request.Questions.Select((question, i) => new
            {
                kind = "question", id = request.Id + ":" + i, question.Question, question.Options, question.AllowMultiple,
                blocking = request.Blocking
            }));
        return EmitAsync(new { type = "interactions", conversationId, seq, actionId, items });
    }

    // WebUiSync: every submitted answer must name a waiting question of this conversation
    // and satisfy its options; one bad entry discards the whole submission.
    private async Task SubmitQuestionsAsync(JsonElement answers)
    {
        if (answers.ValueKind != JsonValueKind.Object || !answers.EnumerateObject().Any()) return;
        var visible = runtime.Questions.Requests.Where(request => request.ConversationId == Target).ToArray();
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
    private async Task ExtraAsync(JsonElement command, ChatModelState models)
    {
        switch (Text(command, "type"))
        {
            case "system_prompt":
                await runtime.SetConversationSystemPromptAsync(Target, Text(command, "value"), token);
                break;
            case "advanced":
                var parameters = GenerationParameters.Read(Value(command, "parameters"));
                parameters.Validate();
                await runtime.SetGenerationParametersAsync(Target, parameters, token);
                break;
            case "compact" when conversationId != null:
                var options = runtime.ReadContextOptions();
                var config = runtime.CompactConfiguration(models.Configuration ?? throw new InvalidOperationException(),
                    Text(command, "modelId"), options.PreserveSystemPrompt);
                if (await runtime.CompactAsync(Target, config, checked((int)Number(command, "retainCount")),
                    Text(command, "text") ?? options.Prompt, options.PreserveSystemPrompt, token) is null)
                    await EmitAsync(new { type = "snackbar", message = "No history to compact or conversation busy." });
                break;
            case "recompact" when conversationId != null:
                string row = Text(command, "messageId") ?? throw new InvalidOperationException();
                if (!row.StartsWith("compact_", StringComparison.Ordinal) ||
                    runtime.Store.ReadSnapshot(Target) is not { } graph ||
                    !DesktopRuntime.SelectedMessages(graph).Any(message => message.Id == row)) throw new InvalidOperationException();
                var defaults = runtime.ReadContextOptions();
                var chosen = runtime.CompactConfiguration(models.Configuration ?? throw new InvalidOperationException(),
                    defaults.Model, defaults.PreserveSystemPrompt);
                if (await runtime.CompactAsync(Target, chosen, defaults.RetainCount, defaults.Prompt, defaults.PreserveSystemPrompt,
                    token, replaceMessageId: row) is null)
                    await EmitAsync(new { type = "snackbar", message = "Unable to recompact this message." });
                break;
            case "question_submit":
                await SubmitQuestionsAsync(Value(command, "answers"));
                break;
            case "question_skip":
                if (Text(command, "requestId") is { } skipped && runtime.Questions.Requests
                    .FirstOrDefault(request => request.ConversationId == Target &&
                        request.Questions.Select((_, i) => request.Id + ":" + i).Contains(skipped)) is { } dropped)
                    await runtime.Questions.SubmitAsync(dropped.Id,
                        dropped.Questions.Select(_ => new UserAnswer([], null, false)).ToArray());
                break;
            case "shell_decision":
                if (runtime.ShellConfirmation.Pending is { } pending && pending.ConversationId == Target &&
                    approval is { } prompt && prompt.Sequence == seq && prompt.RequestId == pending.Id &&
                    Text(command, "connectionId") == Id && Text(command, "conversationId") == Target &&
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
    }
}
