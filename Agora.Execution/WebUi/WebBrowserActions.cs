using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private object Advanced()
    {
        var defaults = runtime.ReadGenerationDefaults();
        var overrides = runtime.ReadGenerationParameters(Target);
        return new
        {
            overrides, defaults, contextPresets = GenerationParameters.ContextPresets,
            contextLabels = GenerationParameters.ContextPresets.Select(value => ContextUsage.CompactLabel(value)),
            contextOverrideLabel = overrides.ContextWindow is { } value ? ContextUsage.CompactLabel(value) : null,
            contextDefaultLabel = ContextUsage.CompactLabel(defaults.ContextWindow ?? 262144),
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

    private void InteractionChanged() => Changed("");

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
                kind = "question", id = request.Id + ":" + i, question.Question, question.Options, question.AllowMultiple
            }));
        return EmitAsync(new { type = "interactions", conversationId, seq, actionId, items });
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
                var answers = Value(command, "answers");
                foreach (var request in runtime.Questions.Requests.Where(request => request.ConversationId == Target))
                {
                    var values = request.Questions.Select((_, i) => Value(answers, request.Id + ":" + i)).ToArray();
                    if (values.Any(item => item.ValueKind != JsonValueKind.Object)) continue;
                    await runtime.Questions.SubmitAsync(request.Id, values.Select(item =>
                        new UserAnswer(Value(item, "choices").EnumerateArray().Select(c => c.GetString()!).ToArray(),
                            Text(item, "text"), Flag(item, "answered"))).ToArray());
                }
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

    private async Task SearchAsync(JsonElement command)
    {
        string query = Text(command, "text") ?? "";
        long revision = Number(command, "revision");
        bool local = Text(command, "type") == "conversation_search";
        List<object> results = [];
        if (query.Length is > 0 and <= 4096)
        {
            IEnumerable<string> ids = local ? [Target] : runtime.Store.ReadConversations().Select(row => row.Id);
            foreach (string id in ids)
            {
                token.ThrowIfCancellationRequested();
                if (results.Count >= (local ? 10000 : 100)) break;
                if (runtime.Store.ReadSnapshot(id) is not { } graph) continue;
                var snippets = new List<object>();
                foreach (var row in DesktopRuntime.SelectedMessages(graph).Where(IsVisible))
                {
                    string body = Text(row.Payload.Element, "text") ?? "";
                    int cursor = 0, occurrence = 0;
                    while (body.IndexOf(query, cursor, StringComparison.OrdinalIgnoreCase) is >= 0 and var start)
                    {
                        int endExclusive = start + query.Length;
                        if (!local)
                        {
                            snippets.Add(new { text = body[Math.Max(0, start - 20)..Math.Min(body.Length, endExclusive + 20)] });
                            break;
                        }
                        results.Add(new { messageId = row.Id, start, endExclusive, occurrence, key = row.Id + ":" + occurrence++ });
                        cursor = endExclusive;
                        if (results.Count >= 10000) break;
                    }
                    if (snippets.Count >= 2 || results.Count >= 10000) break;
                }
                if (!local && (snippets.Count != 0 || graph.Conversation.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    results.Add(new { id, graph.Conversation.Title, score = snippets.Count, snippets });
            }
        }
        if (local)
            await EmitAsync(new { type = "conversation_search", connectionId = Id, conversationId, seq, revision, query, searching = false, matches = results });
        else
            await EmitAsync(new { type = "search", connectionId = Id, revision, query, searching = false, items = results });
    }
}
