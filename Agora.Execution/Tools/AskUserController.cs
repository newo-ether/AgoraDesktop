using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed record UserQuestion(string Question, IReadOnlyList<string> Options, bool AllowMultiple);
public sealed record UserAnswer(IReadOnlyList<string> Choices, string? Text, bool Answered);
public sealed record UserQuestionSet(string Id, string ConversationId, IReadOnlyList<UserQuestion> Questions, bool Blocking, bool Delivering)
{
    public bool FromAutomation { get; init; }
}

// Exact set identities own both blocking results and nonblocking FIFO delivery.
public sealed class AskUserController
{
    private sealed class Pending(UserQuestionSet request, Func<MessageSource, Task> deliver)
    {
        public UserQuestionSet Request = request;
        public Func<MessageSource, Task> Deliver { get; } = deliver;
        public TaskCompletionSource<IReadOnlyList<UserAnswer>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly object gate = new();
    private readonly List<Pending> pending = [];
    public event Action? Changed;
    public IReadOnlyList<UserQuestionSet> Requests { get { lock (gate) return pending.Select(p => p.Request).ToArray(); } }

    public async Task<AgentToolResult> AskAsync(string conversationId, JsonElement arguments, Func<MessageSource, Task> deliver,
        CancellationToken token, TimeSpan? timeout = null, bool automation = false)
    {
        token.ThrowIfCancellationRequested();
        bool blocking = !arguments.TryGetProperty("blocking", out var value) || value.GetBoolean();
        var questions = Parse(arguments);
        var request = new Pending(new UserQuestionSet(Guid.NewGuid().ToString("N"), conversationId, questions, blocking, false)
            { FromAutomation = automation }, deliver);
        lock (gate) pending.Add(request);
        Notify();
        if (!blocking) return new(JsonSerializer.Serialize(new { delivery = "queued", questions = questions.Count,
            detail = "The questions are waiting for the user. Answers will arrive as a user message; do not invent them." }));
        try
        {
            IReadOnlyList<UserAnswer> answers;
            try
            {
                answers = await request.Completion.Task.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A submission at the deadline wins if it already removed the request.
                lock (gate)
                {
                    if (pending.Remove(request))
                        request.Completion.TrySetResult(questions.Select(_ => new UserAnswer([], null, false)).ToArray());
                }
                answers = await request.Completion.Task.ConfigureAwait(false);
            }
            object result = answers.Count == 1 ? Format(questions[0], answers[0], includeQuestion: false) :
                new { answers = answers.Select((answer, index) => Format(questions[index], answer, includeQuestion: true)).ToArray() };
            return new(JsonSerializer.Serialize(result));
        }
        finally { lock (gate) pending.Remove(request); Notify(); }
    }

    public async Task<bool> SubmitAsync(string id, IReadOnlyList<UserAnswer> answers)
    {
        Pending request;
        lock (gate)
        {
            request = pending.SingleOrDefault(p => p.Request.Id == id)!;
            if (request is null || request.Request.Delivering) return false;
            Validate(request.Request.Questions, answers);
            if (request.Request.Blocking)
            {
                pending.Remove(request);
                request.Completion.TrySetResult(answers.Select(a => new UserAnswer(a.Choices.ToArray(), a.Text, a.Answered)).ToArray());
            }
            else request.Request = request.Request with { Delivering = true };
        }
        Notify();
        if (request.Request.Blocking) return true;
        try
        {
            if (answers.Any(a => a.Answered))
            {
                // Android AskUserController.submitAll: each question keeps its answer body as the
                // structured source, and the readable text is the same question/answer pairs.
                var source = MessageSource.AskUserAnswers(request.Request.Questions.Select((question, index) =>
                    new MessageSourceAskUser(question.Question, answers[index].Answered ? AnswerBody(answers[index]) : null)));
                await request.Deliver(source).ConfigureAwait(false);
            }
            lock (gate) pending.Remove(request);
            Notify();
            return true;
        }
        catch
        {
            lock (gate) request.Request = request.Request with { Delivering = false };
            Notify();
            throw;
        }
    }

    // Android AskUserController.answerBody: picked options first, then whatever the user typed.
    private static string AnswerBody(UserAnswer answer)
    {
        var parts = new List<string>();
        if (answer.Choices.Count > 0) parts.Add(string.Join(", ", answer.Choices));
        if (!string.IsNullOrWhiteSpace(answer.Text)) parts.Add(answer.Text!);
        return string.Join("\n", parts);
    }

    private static object Format(UserQuestion question, UserAnswer answer, bool includeQuestion)
    {
        var result = new Dictionary<string, object?> { ["answered"] = answer.Answered };
        if (includeQuestion) result["question"] = question.Question;
        if (answer.Answered) { result["choices"] = answer.Choices; result["text"] = answer.Text; }
        else result["detail"] = "The user did not answer. Do not invent an answer.";
        return result;
    }
    private static IReadOnlyList<UserQuestion> Parse(JsonElement args)
    {
        var group = args.TryGetProperty("questions", out var sets) && sets.ValueKind == JsonValueKind.Array && sets.GetArrayLength() > 0;
        var single = args.TryGetProperty("question", out var question) && !string.IsNullOrWhiteSpace(question.GetString());
        if (group && single || !group && !single) throw new ArgumentException("Use one question or one question set.");
        var items = group ? sets.EnumerateArray().ToArray() : [args];
        if (items.Length > 5) throw new ArgumentException("Ask at most five related questions.");
        return items.Select(item =>
        {
            var text = item.GetProperty("question").GetString();
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            var options = item.TryGetProperty("options", out var choices) ? choices.EnumerateArray().Select(c => c.GetString()!)
                .Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToArray() : [];
            return new UserQuestion(text, Array.AsReadOnly(options), item.TryGetProperty("allow_multiple", out var multiple) && multiple.GetBoolean());
        }).ToArray();
    }
    private static void Validate(IReadOnlyList<UserQuestion> questions, IReadOnlyList<UserAnswer> answers)
    {
        if (questions.Count != answers.Count) throw new ArgumentException("Answer the exact question set.");
        for (int i = 0; i < answers.Count; i++)
        {
            var answer = answers[i];
            var question = questions[i];
            if (answer.Choices.Distinct(StringComparer.Ordinal).Count() != answer.Choices.Count ||
                answer.Choices.Any(c => !question.Options.Contains(c, StringComparer.Ordinal)) ||
                !question.AllowMultiple && (answer.Choices.Count > 1 || answer.Choices.Count != 0 && !string.IsNullOrWhiteSpace(answer.Text)) ||
                answer.Answered != (answer.Choices.Count > 0 || !string.IsNullOrWhiteSpace(answer.Text)))
                throw new ArgumentException("Answer choices do not match this question.");
        }
    }
    private void Notify()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
            try { ((Action)handler)(); } catch { /* Presentation cannot change answer ownership. */ }
    }

    public AgentTool Tool(string conversationId, Func<MessageSource, Task> deliver, Func<bool> enabled,
        Func<TimeSpan>? timeout = null, bool automation = false) => new("ask_user",
        "Ask one question or up to five related questions. Blocking waits for explicit answers or Skip; nonblocking returns now and answers arrive through the ordinary user queue.",
        new JsonObjectPayload("""
        {"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}},"allow_multiple":{"type":"boolean"},"blocking":{"type":"boolean"},"questions":{"type":"array","maxItems":5,"items":{"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}},"allow_multiple":{"type":"boolean"}},"required":["question"]}}}}
        """), (args, token) => enabled() ? AskAsync(conversationId, args, deliver, token, timeout?.Invoke(), automation)
            : Task.FromResult(new AgentToolResult("Ask User access is disabled.", true)));
}
