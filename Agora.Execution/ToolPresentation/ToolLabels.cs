using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

/// <summary>Resolves both native and imported tool segments without mutating their original payload.</summary>
public static partial class ToolLabels
{
    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? v : default;
    private static string? Primitive(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Decoded(value),
        JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.GetRawText(),
        _ => null
    };
    // A streamed JSON string can end after the first half of a surrogate pair.
    // JsonElement.Parse accepts that token, but GetString then rejects it.
    private static string? Decoded(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? Text(JsonElement obj, string key) => Primitive(Field(obj, key));
    private static string? Payload(JsonElement obj, string key) => Field(obj, key) is
        { ValueKind: JsonValueKind.Object or JsonValueKind.Array } value ? value.GetRawText() : Text(obj, key);
    private static int? Int(JsonElement obj, string key) => int.TryParse(Text(obj, key), out var n) ? n : null;
    private static int? Size(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } list ? list.GetArrayLength() : null;
    private static string? NotBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static JsonElement Parse(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return default;
        try { return JsonElement.Parse(source); }
        catch (JsonException) { return default; }
        catch (ArgumentException) { return default; }
    }

    private static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = Regex.Replace(text, @"\s+", " ").Trim();
        if (value.Length <= 120) return value;
        return value[..(char.IsHighSurrogate(value[118]) ? 118 : 119)] + "…";
    }

    private static bool Shell(string kind) =>
        kind is "SHELL_EXECUTE" or "SHELL_JOB_GET" or "SHELL_JOB_WAIT" or "SHELL_JOB_STOP";

    public static string State(JsonElement segment) => Resolve(segment).State;

    public static Presentation Resolve(JsonElement segment)
    {
        string name = NameOf(segment), kind = Kind(segment);
        string? rawArgs = RawArgs(segment);
        if (name == Malformed)
        {
            var original = Parse(rawArgs);
            name = NotBlank(Text(original, "original_name")) ?? name;
            rawArgs = Text(original, "original_arguments") ?? rawArgs;
        }

        string? raw = Payload(segment, "toolResult");
        string? structured = Payload(segment, "toolStructuredResult");
        string? plain = Text(segment, "toolResultText");
        string? progress = Text(segment, "toolProgress");
        string? wireState = Text(segment, "toolState")?.ToLowerInvariant() switch
        {
            "calling" => "CALLING",
            "running" or "in_progress" or "searching" => "RUNNING",
            "succeeded" or "completed" => "COMPLETED",
            "failed" or "error" => "FAILED",
            "empty" => "EMPTY",
            "stopped" or "cancelled" => "STOPPED",
            "background_running" => "BACKGROUND_RUNNING",
            "timed_out" => "TIMED_OUT",
            _ => null
        };
        bool hosted = Text(segment, "type") == "hosted_tool";
        if (hosted)
        {
            raw ??= NotBlank(Text(segment, "content"));
            // A running code execution keeps its content so the detail can show the code;
            // the provider never streams output for it.
            if (wireState is "CALLING" or "RUNNING" && name != "code_execution") { progress ??= raw; raw = null; }
        }
        else if (wireState == "RUNNING") progress ??= NotBlank(Text(segment, "content"));

        var envelope = Parse(structured ?? (kind is "MEMORY_READ" or "SKILL_READ" or "MCP" ? null : raw));
        var result = Shell(kind) && Field(envelope, "result") is { ValueKind: JsonValueKind.Object } nested
            ? nested : envelope;
        if (hosted && rawArgs == null && kind == "WEB_SEARCH")
        {
            var hostedData = raw == null ? Parse(progress) : envelope;
            rawArgs = Payload(hostedData, "arguments") ?? Payload(hostedData, "action");
            if (rawArgs == null && Field(Field(hostedData, "grounding"), "webSearchQueries")
                is { ValueKind: JsonValueKind.Array } queries)
            {
                var query = string.Join(" · ", queries.EnumerateArray().Select(Primitive)
                    .Where(q => !string.IsNullOrWhiteSpace(q)));
                if (query.Length > 0) rawArgs = JsonSerializer.Serialize(new { query });
            }
        }
        if (hosted && rawArgs == null && name == "code_execution")
            rawArgs = Payload(raw == null ? Parse(progress) : envelope, "code");
        string? ReadResult(string key) => Text(result, key) ?? Text(envelope, key);
        string? jobState = Shell(kind) ? Text(result, "state")?.ToLowerInvariant() : null;
        string? jobId = Text(envelope, "job_id") ?? Text(result, "job_id");
        bool timedOut = jobState == "timed_out" || jobState == null &&
            (Text(result, "timed_out") == "true" || Text(envelope, "timed_out") == "true");
        bool background = Text(envelope, "background") == "true" ||
            jobState is "running" or "stopping" or "settling" && jobId != null;

        // Streamed commands and file writes may grow very large. Use a small grammar-aware prefix
        // until a terminal result is present. Do not reparse the full content while the call grows.
        bool awaitingResult = raw == null && structured == null;
        var args = awaitingResult ? default : Parse(rawArgs);
        var hints = args.ValueKind != JsonValueKind.Object ? HintRoot(rawArgs, 4096) : default;
        string? ReadArg(string key) => Text(args, key) ?? HintContent(Hint(hints, key));
        var (subject, readCount) = Subject(kind, args, hints, ReadArg, ReadResult);
        int? count = SemanticCount(kind, result) ?? readCount;
        if (kind == "CONVERSATION_SEARCH" && count == null &&
            result.ValueKind == JsonValueKind.Undefined && (structured ?? raw) is { } text)
            count = Size(Hint(HintRoot(text, text.Length), "results"), "values");

        string? errorCode = NotBlank(ReadResult("error"));
        bool transfer = kind == "FILE_TRANSFER";
        bool receipt = transfer && ValidReceipt(result);
        bool invalidReceipt = transfer && wireState != "STOPPED" && !receipt &&
            (!awaitingResult || wireState is "COMPLETED" or "EMPTY");
        bool transferFailed = transfer && (Text(result, "ok") == "false" || Text(result, "failed") == "true" ||
            Field(result, "error").ValueKind == JsonValueKind.Object || errorCode != null);
        bool declaredEmpty = !transfer && errorCode == "no_results";
        string? codeOutcome = name == "code_execution" ? Text(Field(envelope, "result"), "outcome") : null;
        bool codeFailed = codeOutcome != null &&
            codeOutcome.ToUpperInvariant() is not ("OUTCOME_OK" or "OK" or "SUCCESS");
        bool failed = !declaredEmpty && (errorCode != null || wireState == "FAILED" || invalidReceipt ||
            transferFailed || codeFailed || Text(result, "failed") == "true" || Text(envelope, "failed") == "true");
        bool empty = raw?.Length == 0 || count == 0 || declaredEmpty || kind switch
        {
            "TODO_READ" or "SUBAGENT_LIST" => result.ValueKind == JsonValueKind.Array && result.GetArrayLength() == 0,
            "SUBAGENT_WAIT" => Size(result, "results") == 0,
            "FILE_READ" => string.IsNullOrEmpty(Text(result, "content")),
            _ => false
        };
        string pending = wireState ?? (string.IsNullOrEmpty(progress) ? "CALLING" : "RUNNING");
        string state = (transfer, raw) switch
        {
            (true, _) when wireState == "STOPPED" => "STOPPED",
            (true, _) when failed => "FAILED",
            (true, _) => awaitingResult ? pending : "COMPLETED",
            (_, null) => pending,
            _ when timedOut => "TIMED_OUT",
            _ when failed => "FAILED",
            _ when jobState is "stopped" or "interrupted" => "STOPPED",
            _ when empty => "EMPTY",
            _ when background => "BACKGROUND_RUNNING",
            _ => wireState ?? "COMPLETED"
        };

        string? error = null;
        if (failed && !timedOut)
        {
            if (transfer) error = TransferError(result, plain ?? raw);
            else if (errorCode != null)
                error = NotBlank(ReadResult("message") ?? ReadResult("detail")) ?? errorCode.Replace('_', ' ');
            else error = NotBlank(ReadResult("message")) ??
                (envelope.ValueKind != JsonValueKind.Object && Parse(plain ?? raw).ValueKind == JsonValueKind.Undefined
                    ? NotBlank(plain ?? raw) : null);
        }

        int? exit = Int(result, "exit_code") ?? Int(envelope, "exit_code");
        if (RemoteShell(segment, name))
        {
            subject = ReadArg("command") ?? ReadArg("cmd") ?? RemoteCommand(args, hints);
            exit ??= Int(result, "exitCode");
            if (exit == null && raw != null &&
                Regex.Match(raw, @"Process exited with code (-?\d+)\r?\n").Groups[1].Value is { Length: > 0 } number &&
                int.TryParse(number, out int parsed)) exit = parsed;
        }
        return new Presentation
        {
            Name = name, Kind = kind, State = state, Arguments = args, Result = result,
            RawArguments = rawArgs, RawResult = raw, RawStructuredResult = structured, RawTextResult = plain,
            LiveOutput = progress, JobState = jobState, JobId = jobId, ExitCode = exit, ErrorMessage = error,
            Subject = Normalize(subject), Count = count,
            // StreamingToolArgumentHints parity: the server hint stays readable while the
            // arguments JSON is still an open prefix, e.g. when a long command streams first.
            Device = Text(envelope, "server") ?? Text(result, "server") ?? Text(segment, "toolTarget") ??
                HintContent(Hint(hints, "server")),
            Provider = kind == "WEB_SEARCH" ? ReadResult("provider") ??
                (name == "google_search" ? "Google" : name == "deepseek_search" ? "DeepSeek" : null) : null,
            Operation = ReadArg("operation")?.Trim().ToLowerInvariant(),
            Destination = Normalize(transfer ? Endpoint("destination", ReadArg, ReadResult) : ReadArg("new_name")),
            Outcome = kind switch
            {
                "ASK_USER" when Text(result, "delivery") == "queued" => "queued",
                "ASK_USER" when Text(result, "answered") == "true" => "answered",
                "ASK_USER" when Text(result, "answered") == "false" => "skipped",
                "ASK_USER" when Size(result, "answers") != null => "answers",
                "FILE_TRANSFER" when invalidReceipt && !transferFailed => "invalid_receipt",
                "FILE_TRANSFER" or "LOOP_STOP" => Text(result, "status"),
                _ => null
            },
            TransferBytes = receipt ? Field(result, "bytes").GetInt64() : null,
            AnsweredCount = kind == "ASK_USER" && Field(result, "answers") is { ValueKind: JsonValueKind.Array } answers
                ? answers.EnumerateArray().Count(answer => Text(answer, "answered") == "true") : null
        };
    }

    private static string? RemoteCommand(JsonElement args, JsonElement hints)
    {
        var parts = Field(args, "command");
        if (parts.ValueKind != JsonValueKind.Array) parts = Field(args, "cmd");
        bool streaming = parts.ValueKind != JsonValueKind.Array;
        if (streaming)
        {
            var command = Hint(hints, "command");
            if (command.ValueKind == JsonValueKind.Undefined) command = Hint(hints, "cmd");
            if (Text(command, "complete") != "true") return null;
            parts = Field(command, "values");
        }
        if (parts.ValueKind != JsonValueKind.Array || parts.EnumerateArray().Any(item =>
                streaming ? Text(item, "kind") != "STRING" : item.ValueKind != JsonValueKind.String)) return null;
        return string.Join(' ', parts.EnumerateArray().Select(part =>
        {
            string value = (streaming ? HintContent(part) : Primitive(part)) ?? "";
            return value.Any(char.IsWhiteSpace) ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
        }));
    }
}
