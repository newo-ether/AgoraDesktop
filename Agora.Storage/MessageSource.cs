using System.Text.Json;
using System.Text.Json.Nodes;
namespace Agora.Storage;
// Android core/model MessageSource: where an automatically produced user message came from.
// Only messages the app sends on the user's behalf carry a source: a Task run prompt, a Loop
// cycle prompt, the answers to non-blocking ask_user questions, or a Subagent instruction and
// result. The stored text stays the clean readable form; the source is the structured record.
public sealed record MessageSourceAskUser(string Question, string? Answer);
public sealed record MessageSourceSubagentResult(string Name, string Status, string? ErrorText = null, string? ErrorCode = null);
public sealed record MessageSource(
    string Kind,
    IReadOnlyList<MessageSourceAskUser>? AskUser = null,
    IReadOnlyDictionary<string, string>? SubagentResults = null,
    MessageSourceSubagentResult? SubagentResult = null)
{
    public const string TaskKind = "task";
    public const string LoopKind = "loop";
    public const string AskUserKind = "ask_user";
    public const string SubagentKind = "subagent";
    // Stored text for a skipped question; the UI shows its own localized label instead.
    public const string NoAnswer = "(No answer)";
    public static MessageSource Task { get; } = new(TaskKind);
    public static MessageSource Loop { get; } = new(LoopKind);
    public static MessageSource Subagent { get; } = new(SubagentKind);
    public static MessageSource AskUserAnswers(IEnumerable<MessageSourceAskUser> items)
    {
        var list = items.ToArray();
        if (list.Length == 0) throw new ArgumentException("Ask User answers require at least one question.", nameof(items));
        return new(AskUserKind, list);
    }
    // The source a run started by automation stamps on its prompt; ordinary sends have none.
    public static MessageSource? ForAutomationRequestKind(string requestKind) => requestKind switch
    {
        "task" => Task,
        "loop" => Loop,
        "subagent" => Subagent,
        _ => null
    };
    // The clean readable text stored as the message text for an ask_user source: each question
    // on its own line followed by its answer, groups separated by a blank line.
    public string AskUserReadableText()
    {
        if (Kind != AskUserKind) throw new InvalidOperationException("Only an Ask User source has readable answers.");
        return string.Join("\n\n", (AskUser ?? []).Select(item => item.Question + "\n" + (item.Answer ?? NoAnswer)));
    }
    public static string? Encode(MessageSource? source)
    {
        if (source is null) return null;
        var json = new JsonObject { ["kind"] = source.Kind };
        if (source.AskUser is { Count: > 0 } items)
        {
            var array = new JsonArray();
            foreach (var item in items)
            {
                var entry = new JsonObject { ["question"] = item.Question };
                if (item.Answer is not null) entry["answer"] = item.Answer;
                array.Add(entry);
            }
            json["askUser"] = array;
        }
        if (source.SubagentResults is { Count: > 0 } results)
        {
            var map = new JsonObject();
            foreach (var (child, receipt) in results) map[child] = receipt;
            json["subagentResults"] = map;
        }
        if (source.SubagentResult is { } snapshot)
        {
            var entry = new JsonObject { ["name"] = snapshot.Name, ["status"] = snapshot.Status };
            if (snapshot.ErrorText is not null) entry["errorText"] = snapshot.ErrorText;
            if (snapshot.ErrorCode is not null) entry["errorCode"] = snapshot.ErrorCode;
            json["subagentResult"] = entry;
        }
        return json.ToJsonString();
    }
    // Unreadable or future-shaped data degrades to an ordinary message rather than failing.
    // The legacy Desktop literal "subagent" (before the structured record) reads as Subagent.
    public static MessageSource? Decode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw == SubagentKind) return Subagent;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var kind) ||
                kind.ValueKind != JsonValueKind.String) return null;
            string name = kind.GetString()!;
            if (name is not (TaskKind or LoopKind or AskUserKind or SubagentKind)) return null;
            List<MessageSourceAskUser>? askUser = null;
            if (root.TryGetProperty("askUser", out var items) && items.ValueKind != JsonValueKind.Null)
            {
                if (items.ValueKind != JsonValueKind.Array) return null;
                askUser = [];
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("question", out var question) ||
                        question.ValueKind != JsonValueKind.String) return null;
                    string? answer = item.TryGetProperty("answer", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                    askUser.Add(new(question.GetString()!, answer));
                }
            }
            Dictionary<string, string>? results = null;
            if (root.TryGetProperty("subagentResults", out var receipts) && receipts.ValueKind != JsonValueKind.Null)
            {
                if (receipts.ValueKind != JsonValueKind.Object) return null;
                results = new(StringComparer.Ordinal);
                foreach (var receipt in receipts.EnumerateObject())
                {
                    if (receipt.Value.ValueKind != JsonValueKind.String) return null;
                    results[receipt.Name] = receipt.Value.GetString()!;
                }
            }
            MessageSourceSubagentResult? snapshot = null;
            if (root.TryGetProperty("subagentResult", out var result) && result.ValueKind != JsonValueKind.Null)
            {
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("name", out var resultName) ||
                    resultName.ValueKind != JsonValueKind.String || !result.TryGetProperty("status", out var status) ||
                    status.ValueKind != JsonValueKind.String) return null;
                snapshot = new(resultName.GetString()!, status.GetString()!,
                    result.TryGetProperty("errorText", out var errorText) && errorText.ValueKind == JsonValueKind.String
                        ? errorText.GetString() : null,
                    result.TryGetProperty("errorCode", out var errorCode) && errorCode.ValueKind == JsonValueKind.String
                        ? errorCode.GetString() : null);
            }
            if (name != AskUserKind && askUser is { Count: > 0 }) return null;
            if (name != SubagentKind && results is { Count: > 0 }) return null;
            if (snapshot is not null && (name != SubagentKind || results is not { Count: 1 })) return null;
            return new(name, askUser, results, snapshot);
        }
        catch (JsonException) { return null; }
    }
    // Legacy completion headers are recognized only against their exact stored child receipt.
    public MessageSourceSubagentResult? SubagentResultDisplay(string text)
    {
        if (Kind != SubagentKind || SubagentResults is not { Count: > 0 }) return null;
        if (SubagentResult is not null) return SubagentResult;
        string header = text.Split('\n', 2)[0];
        if (header.EndsWith('\r')) header = header[..^1];
        if (SubagentResults.Count == 1)
        {
            string childId = SubagentResults.Keys.First();
            foreach (string status in new[] { "completed", "failed", "stopped" })
            {
                string suffix = $" ({childId}) [{status}]";
                if (header.EndsWith(suffix, StringComparison.Ordinal))
                    return new(header[..^suffix.Length], status);
            }
        }
        return new("", "");
    }
}
