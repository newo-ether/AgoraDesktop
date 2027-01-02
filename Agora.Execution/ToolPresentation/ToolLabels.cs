using static Agora.Execution.ToolLabelValues;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

/// <summary>Resolves both native and imported tool segments without mutating their original payload.</summary>
public static class ToolLabels
{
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
        var remote = RemoteCards.Operation(segment, name, rawArgs, args);
        var hints = remote == null && args.ValueKind != JsonValueKind.Object ? HintRoot(rawArgs, 4096) : default;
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
            _ when remote != null && wireState is "STOPPED" or "TIMED_OUT" => wireState,
            _ when remote != null && (failed || Field(envelope, "ok").ValueKind == JsonValueKind.False) => "FAILED",
            _ when remote != null && !awaitingResult => "COMPLETED",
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
            // Same order as Compose: envelope, result object, resolved target, arguments,
            // then the streaming hint for an open arguments prefix.
            Device = Text(envelope, "server") ?? Text(result, "server") ?? Text(segment, "toolTarget") ??
                ReadArg("server"),
            Provider = kind == "WEB_SEARCH" ? ReadResult("provider") ??
                (name == "google_search" ? "Google" : name == "deepseek_search" ? "DeepSeek" : null) : null,
            Operation = name is RemoteCards.Call or RemoteCards.Search ? remote : ReadArg("operation")?.Trim().ToLowerInvariant(),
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

    private static JsonElement HintRoot(string? source, int limit)
    {
        if (string.IsNullOrEmpty(source)) return default;
        if (source.Length > limit)
            source = source[..(char.IsHighSurrogate(source[limit - 1]) ? limit - 1 : limit)];
        var roots = Field(ToolDocuments.Project(source, "en"), "roots");
        return roots.ValueKind == JsonValueKind.Array && roots.GetArrayLength() > 0 ? roots[0] : default;
    }

    private static JsonElement Hint(JsonElement root, string key)
    {
        var entries = Field(root, "entries");
        if (entries.ValueKind == JsonValueKind.Array)
            foreach (var entry in entries.EnumerateArray())
                if (Text(entry, "key") == key && Text(entry, "keyComplete") != "false")
                    return Field(entry, "value");
        return default;
    }

    private static string? HintContent(JsonElement hint) =>
        Text(hint, "kind") == "NULL" ? null : Text(hint, "content");

    private static (string?, int?) Subject(string kind, JsonElement args, JsonElement hints,
        Func<string, string?> arg, Func<string, string?> result)
    {
        if (kind is "MEMORY_READ" or "SKILL_READ")
        {
            var node = Hint(hints, "names");
            var items = Field(args, "names");
            bool partial = items.ValueKind != JsonValueKind.Array;
            if (partial) items = Field(node, "values");
            if (items.ValueKind == JsonValueKind.Array)
            {
                // An unfinished selection is not necessarily a single file.
                if (partial && Text(node, "complete") != "true") return (null, null);
                var selected = items.EnumerateArray()
                    .Select(item => partial ? HintContent(item) : Primitive(item))
                    .Where(name => kind == "MEMORY_READ" ? !string.IsNullOrEmpty(name) : !string.IsNullOrWhiteSpace(name))
                    .ToArray();
                if (kind == "MEMORY_READ" ? items.GetArrayLength() > 0 : selected.Length > 0)
                    return (selected.Length == 1 ? selected[0] : null, selected.Length);
            }
            return (arg("name"), null);
        }
        return (kind switch
        {
            "MEMORY_CREATE" or "MEMORY_EDIT" or "MEMORY_DELETE" or "SKILL_CREATE" or "SKILL_EDIT" or
                "SKILL_DELETE" or "TASK_CREATE" => arg("name"),
            "WEB_SEARCH" or "MCP_SEARCH" or "CONVERSATION_SEARCH" => arg("query"),
            "WEB_FETCH" => arg("url"),
            "CONVERSATION_READ" => result("title") ?? arg("conversation_id"),
            "SHELL_EXECUTE" => arg("command") ?? result("command"),
            "SHELL_JOB_GET" or "SHELL_JOB_WAIT" or "SHELL_JOB_STOP" => arg("job_id") ?? result("job_id"),
            "FILE_READ" or "FILE_WRITE" or "FILE_EDIT" or "IMAGE_VIEW" => arg("path") ?? result("path"),
            "FILE_TRANSFER" => Endpoint("source", arg, result),
            "FILE_GLOB" or "FILE_GREP" => arg("pattern") ?? result("pattern"),
            "IMAGE_GENERATE" => arg("prompt"),
            "TASK_DELETE" => arg("id_or_name") ?? arg("name") ?? arg("task_id"),
            _ => null
        }, null);
    }

    private static int? SemanticCount(string kind, JsonElement result) => kind switch
    {
        "MCP_LIST" => Int(result, "returned") ?? Size(result, "servers"),
        "MCP_SEARCH" => Int(result, "returned") ?? Size(result, "tools"),
        "MEMORY_LIST" or "SKILL_LIST" or "FILE_GLOB" => Size(result, "files"),
        "WEB_SEARCH" => Size(result, "results") ?? Size(Field(result, "action"), "sources") ??
            Size(Field(result, "grounding"), "groundingChunks"),
        "CONVERSATION_SEARCH" => Size(result, "results"),
        "CONVERSATION_LIST" => Size(result, "conversations"),
        "CONVERSATION_READ" => Size(result, "messages"),
        "SHELL_LIST" => Size(result, "devices"),
        "SHELL_JOB_LIST" => Size(result, "jobs"),
        "FILE_GREP" => Size(result, "matches"),
        "TASK_LIST" => Size(result, "tasks"),
        "ASK_USER" => Size(result, "answers") ?? Int(result, "questions") ??
            (Text(result, "answered") is "true" or "false" ? 1 : null),
        _ => null
    };

    private static string? Endpoint(string prefix, Func<string, string?> arg, Func<string, string?> result)
    {
        string? Part(string key) => NotBlank(result(key) ?? arg(key));
        return NotBlank(string.Join(":", new[] { Part(prefix + "_server"), Part(prefix + "_path") }
            .Where(value => value != null)));
    }

    private static string? TransferText(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.String } value ? NotBlank(Decoded(value)) : null;

    private static bool ValidReceipt(JsonElement result) =>
        Text(result, "ok") == "true" && Text(result, "status") is "copied" or "unchanged" &&
        TransferText(result, "source_server") != null && TransferText(result, "source_path") != null &&
        TransferText(result, "destination_server") != null && TransferText(result, "destination_path") != null &&
        Field(result, "bytes") is { ValueKind: JsonValueKind.Number } bytes && bytes.TryGetInt64(out long n) && n >= 0 &&
        TransferText(result, "source_sha256") is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit) &&
        string.Equals(hash, TransferText(result, "destination_sha256"), StringComparison.OrdinalIgnoreCase);

    private static string? TransferError(JsonElement result, string? raw)
    {
        static string? Detail(JsonElement value)
        {
            var nested = Field(value, "error");
            return TransferText(nested, "message") ?? TransferText(value, "message") ??
                TransferText(value, "reason") ?? TransferText(value, "detail") ??
                TransferText(nested, "detail") ?? TransferText(nested, "code") ?? TransferText(value, "error");
        }
        string? message = Detail(result)?.Trim();
        for (int depth = 0; depth < 3 && message?.StartsWith('{') == true; depth++)
        {
            var inner = Detail(Parse(message));
            if (inner == null) break;
            message = inner.Trim();
        }
        return message ?? (Parse(raw).ValueKind == JsonValueKind.Undefined ? NotBlank(raw) : null);
    }

    private const string Malformed = "agora_malformed_tool_call";

    private static string Canonical(string name) => name switch
    {
        "search_conversations" => "conversation_search",
        "list_conversations" => "conversation_list",
        "read_conversation" => "conversation_read",
        "gemini_google_search" => "google_search",
        "gemini_code_execution" => "code_execution",
        "imageGeneration" => "image_generate",
        _ => BuiltInToolNames.Canonical(name)
    };

    private static string ProtocolName(JsonElement segment) =>
        Text(segment, "toolName") ?? Text(Field(segment, "toolCall"), "name") ?? "";

    private static string? RawArgs(JsonElement segment) =>
        Payload(segment, "toolArgs") ?? Payload(Field(segment, "toolCall"), "arguments");

    private static string NameOf(JsonElement segment)
    {
        string name = ProtocolName(segment);
        if (Text(segment, "remoteToolSource") == null) return Canonical(name);
        return name is "image_generation" or "image_generation_call" or "imageGeneration" ? "image_generate" : name;
    }

    public static string Name(JsonElement segment)
    {
        var name = NameOf(segment);
        if (name != Malformed) return name;
        return NotBlank(Text(Parse(RawArgs(segment)), "original_name")) ?? name;
    }

    private static string KindOf(string name) => Canonical(name) switch
    {
        "memory_list" => "MEMORY_LIST",
        "memory_read" or "active_memory_read" => "MEMORY_READ",
        "memory_create" => "MEMORY_CREATE",
        "memory_edit" => "MEMORY_EDIT",
        "memory_delete" => "MEMORY_DELETE",
        "active_memory_update" => "MEMORY_UPDATE_ACTIVE",
        "skill_list" => "SKILL_LIST",
        "skill_read" => "SKILL_READ",
        "skill_create" => "SKILL_CREATE",
        "skill_edit" => "SKILL_EDIT",
        "skill_delete" => "SKILL_DELETE",
        "web_search" or "openai_search" or "deepseek_search" or "google_search" => "WEB_SEARCH",
        "web_fetch" => "WEB_FETCH",
        "conversation_search" => "CONVERSATION_SEARCH",
        "conversation_list" => "CONVERSATION_LIST",
        "conversation_read" => "CONVERSATION_READ",
        "shell_list" => "SHELL_LIST",
        "shell_exec" => "SHELL_EXECUTE",
        "shell_job_list" => "SHELL_JOB_LIST",
        "shell_job_get" => "SHELL_JOB_GET",
        "shell_job_wait" => "SHELL_JOB_WAIT",
        "shell_job_stop" => "SHELL_JOB_STOP",
        "file_read" => "FILE_READ",
        "file_write" => "FILE_WRITE",
        "file_transfer" => "FILE_TRANSFER",
        "file_edit" or "file_multi_edit" => "FILE_EDIT",
        "file_glob" => "FILE_GLOB",
        "file_grep" => "FILE_GREP",
        "file_view_image" => "IMAGE_VIEW",
        "image_generate" => "IMAGE_GENERATE",
        "task_create" => "TASK_CREATE",
        "task_list" => "TASK_LIST",
        "task_delete" => "TASK_DELETE",
        "loop_start" => "LOOP_START",
        "loop_status" => "LOOP_STATUS",
        "loop_stop" => "LOOP_STOP",
        "phone_claim" or "phone_release" or "phone_screenshot" or "phone_ui_tree" or "phone_tap" or
            "phone_long_press" or "phone_swipe" or "phone_type" or "phone_key" or "phone_app_launch" or "phone_app_list" => "PHONE",
        "ask_user" => "ASK_USER",
        "todo_read" => "TODO_READ",
        "todo_update" => "TODO_UPDATE",
        "agent_spawn" => "SUBAGENT_SPAWN",
        "agent_send_message" => "SUBAGENT_SEND",
        "agent_wait" => "SUBAGENT_WAIT",
        "agent_list" => "SUBAGENT_LIST",
        "agent_stop" => "SUBAGENT_STOP",
        "agent_delete" => "SUBAGENT_DELETE",
        "mcp_list_servers" => "MCP_LIST",
        "mcp_search_tools" => "MCP_SEARCH",
        var value when value.StartsWith("mcp_", StringComparison.Ordinal) => "MCP",
        _ => "UNKNOWN"
    };

    private static bool RemoteShell(JsonElement segment, string name)
    {
        if (Text(segment, "remoteToolSource") is not ("filo" or "codex-desktop" or "codex-cli" or "claude-desktop" or "claude-cli"))
            return false;
        if (name.StartsWith("functions.", StringComparison.Ordinal) || name.StartsWith("functions/", StringComparison.Ordinal))
            name = name[10..];
        return name is "Bash" or "PowerShell" or "shell" or "exec_command" or "shell_command" or "execute_shell_command";
    }

    public static string Kind(JsonElement segment)
    {
        string name = NameOf(segment);
        return RemoteShell(segment, name) ? "SHELL_EXECUTE" : KindOf(name);
    }

    private static string Words(string value, bool mcp = false)
    {
        var words = mcp ? Regex.Split(value.Trim(), @"[\s._-]+") : value.Split('_');
        var title = string.Join(' ', words.Select(word => word.Length == 0 ? "" :
            char.ToUpperInvariant(word[0]) + word[1..]));
        return Regex.Replace(title, @"(?<=/)\p{Ll}", m => m.Value.ToUpperInvariant());
    }

    public static string Title(JsonElement segment, string language)
    {
        var name = Canonical(Name(segment));
        var kind = KindOf(name);
        if (name is RemoteCards.Call or RemoteCards.Search &&
            RemoteCards.Title(segment, name, RawArgs(segment), language) is { } title) return title;
        if (kind == "MCP" && NameOf(segment) != Malformed)
        {
            var remoteName = NotBlank(Text(segment, "toolDisplayName")) ??
                Regex.Match(name, @"^mcp_[A-Za-z0-9]+_(.+)_[0-9a-fA-F]{6}$").Groups[1].Value;
            return NotBlank(Words(remoteName, true)) ?? "MCP";
        }

        string? key = kind switch
        {
            "MEMORY_LIST" => "tool_look_up_memories",
            "MEMORY_CREATE" => "tool_add_memory",
            "MEMORY_EDIT" => "tool_edit_memory",
            "MEMORY_DELETE" => "tool_delete_memory",
            "MEMORY_UPDATE_ACTIVE" => "tool_update_active_memory",
            "SKILL_LIST" => "tool_list_skills",
            "SKILL_READ" => "tool_read_skill",
            "SKILL_CREATE" => "tool_create_skill",
            "SKILL_EDIT" => "tool_edit_skill",
            "SKILL_DELETE" => "tool_delete_skill",
            "WEB_FETCH" => "tool_web_fetch",
            "CONVERSATION_SEARCH" => "tool_search_conversations",
            "CONVERSATION_LIST" => "tool_list_conversations",
            "CONVERSATION_READ" => "tool_read_conversation",
            "SHELL_LIST" => "tool_list_shells",
            "SHELL_EXECUTE" => "tool_execute_shell",
            "SHELL_JOB_LIST" => "tool_shell_jobs",
            "SHELL_JOB_GET" => "tool_shell_job",
            "SHELL_JOB_WAIT" => "tool_wait_for_job",
            "SHELL_JOB_STOP" => "tool_stop_shell_job",
            "FILE_READ" => "tool_file_read",
            "FILE_WRITE" => "tool_file_write",
            "FILE_TRANSFER" => "tool_file_transfer",
            "FILE_EDIT" => "tool_file_edit",
            "FILE_GLOB" => "tool_file_glob",
            "FILE_GREP" => "tool_file_grep",
            "IMAGE_VIEW" => "tool_view_image",
            "IMAGE_GENERATE" => "tool_generate_image",
            "TASK_CREATE" => "tool_create_task",
            "TASK_LIST" => "tool_list_tasks",
            "TASK_DELETE" => "tool_delete_task",
            "LOOP_START" => "tool_start_loop",
            "LOOP_STATUS" => "tool_loop_status",
            "LOOP_STOP" => "tool_stop_loop",
            "ASK_USER" => "tool_ask_user",
            "TODO_READ" => "tool_read_todo",
            "TODO_UPDATE" => "tool_update_todo",
            "SUBAGENT_SPAWN" => "tool_spawn_agent",
            "SUBAGENT_SEND" => "tool_send_agent_message",
            "SUBAGENT_WAIT" => "tool_wait_agents",
            "SUBAGENT_LIST" => "tool_list_agents",
            "SUBAGENT_STOP" => "tool_stop_agent",
            "SUBAGENT_DELETE" => "tool_delete_agent",
            "MCP_LIST" => "tool_list_mcp_servers",
            "MCP_SEARCH" => "tool_search_mcp_tools",
            "MEMORY_READ" => name == "active_memory_read" ? "tool_read_active_memory" : "tool_read_memory",
            "PHONE" => name,
            "WEB_SEARCH" => name == "web_search" ? "tool_web_search" : name,
            _ => name == "code_execution" ? name : null
        };
        return key == null ? Words(NotBlank(name) ?? ToolStrings.Get(language, "tool_context")) : ToolStrings.Get(language, key);
    }

    // A snapshot of the segment's display state. The provider's original wire payload stays unchanged.
    public sealed record Presentation
    {
        public required string Kind { get; init; }
        public required string Name { get; init; }
        public required string State { get; init; }
        public string? ErrorMessage { get; init; }
        public string? Device { get; init; }
        public string? Subject { get; init; }
        public string? RawArguments { get; init; }
        public string? RawResult { get; init; }
        public string? RawTextResult { get; init; }
        public string? RawStructuredResult { get; init; }
        public string? LiveOutput { get; init; }
        public string? Provider { get; init; }
        public JsonElement Arguments { get; init; }
        public JsonElement Result { get; init; }
        public int? ExitCode { get; init; }
        public int? Count { get; init; }
        public string? JobId { get; init; }
        public string? JobState { get; init; }
        public string? Destination { get; init; }
        public string? Operation { get; init; }
        public string? Outcome { get; init; }
        public long? TransferBytes { get; init; }
        public int? AnsweredCount { get; init; }
        public bool IsActive => State is "CALLING" or "RUNNING";
    }

    public static string Summary(JsonElement segment, string language) => Summary(Resolve(segment), language);

    internal static string? SearxngFailure(Presentation p, string language) =>
        p.Name == "web_search" && Text(p.Result, "provider") == "SearXNG" && Text(p.Result, "error") == "search_error"
            ? Text(p.Result, "reason") switch
            {
                "searxng_url_required" => ToolStrings.Get(language, "searxng_url_required"),
                "searxng_invalid_response" => ToolStrings.Get(language, "searxng_invalid_response"),
                _ => null
            } : null;

    public static string Summary(Presentation p, string language) => new SummaryText(p, language).Format();

    private readonly struct SummaryText(Presentation p, string language)
    {
        private string T(string key, params object?[] args) => ToolStrings.Get(language, key, args);
        private string? subject => p.State is "COMPLETED" or "EMPTY" && p.Kind.StartsWith("SHELL_JOB_", StringComparison.Ordinal)
            ? p.JobId ?? p.Subject : p.Subject;
        private string Target(string with, string fallback) => subject == null ? T(fallback) : T(with, subject);
        private string Count(string with, string fallback) => p.Count == null ? T(fallback) : T(with, p.Count);

        internal string Format()
        {
            if (RemoteCards.Summary(p, language) is { } remote) return remote;
            if (p.State == "FAILED") return Failed();
            if (p.State == "TIMED_OUT") return T("tool_state_timeout");
            if (p.State == "STOPPED") return T(p.JobState == "interrupted" ? "tool_interrupted" :
                Shell(p.Kind) ? "tool_state_stopped" : "tool_execution_stopped");
            if (p.State == "BACKGROUND_RUNNING") return T("tool_background_job_running_default");

            if (p.Kind == "FILE_TRANSFER")
            {
                string route = string.Join(" → ", new[] { subject, p.Destination }.Where(s => s != null));
                if (p.IsActive) return route.Length == 0
                    ? T("tool_transferring_file_default") : T("tool_transferring_file", route);
                if (p.Outcome == "unchanged") return T("tool_transfer_unchanged", route);
                return p.TransferBytes.HasValue
                    ? T("tool_transferred_file", route, p.TransferBytes) : T("tool_transfer_unconfirmed");
            }
            if (p.Kind is "MEMORY_EDIT" or "SKILL_EDIT")
            {
                if (p.Operation == "rename")
                {
                    string key = p.IsActive ? "tool_renaming_file" : "tool_renamed_file";
                    return subject == null || p.Destination == null ? T(key + "_default") : T(key, subject, p.Destination);
                }
                if (p.Operation == "describe")
                    return p.IsActive ? Target("tool_describing_file", "tool_describing_file_default") :
                        Target("tool_described_file", "tool_described_file_default");
            }
            if (p.IsActive) return Active();
            return p.State == "EMPTY" ? Empty() : Completed();
        }

        private string Failed()
        {
            if (SearxngFailure(p, language) is { } search) return search;
            if (p.Name == "phone_claim")
            {
                if (Text(p.Result, "error") == "claim_denied") return T("phone_claim_denied");
                if (Text(p.Result, "error") == "claim_timeout") return T("tool_state_timeout");
            }
            if (FailureReason(p.ErrorMessage) is { } reason) return reason;
            return p.Kind switch
            {
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_failed"),
                "MEMORY_READ" or "SKILL_READ" or "CONVERSATION_READ" or "FILE_READ" =>
                    Target("tool_failed_to_read", "tool_read_failed_default"),
                "MEMORY_CREATE" or "SKILL_CREATE" or "TASK_CREATE" =>
                    Target("tool_failed_to_create", "tool_create_failed_default"),
                "MEMORY_EDIT" or "SKILL_EDIT" or "FILE_EDIT" or "MEMORY_UPDATE_ACTIVE" =>
                    Target("tool_failed_to_update", "tool_update_failed_default"),
                "MEMORY_DELETE" or "SKILL_DELETE" or "TASK_DELETE" =>
                    Target("tool_failed_to_delete", "tool_delete_failed_default"),
                "FILE_TRANSFER" => T(p.Outcome == "invalid_receipt" ? "tool_transfer_unconfirmed" : "tool_transfer_failed"),
                "FILE_WRITE" => Target("tool_failed_to_write", "tool_write_failed_default"),
                "WEB_SEARCH" or "MCP_SEARCH" or "CONVERSATION_SEARCH" or "FILE_GREP" =>
                    Target("tool_failed_to_search", "tool_search_failed"),
                "WEB_FETCH" => Target("tool_failed_to_fetch", "tool_web_fetch_failed"),
                "FILE_GLOB" => Target("tool_failed_to_find", "tool_find_failed_default"),
                "IMAGE_VIEW" => Target("tool_failed_to_view", "tool_view_failed_default"),
                "IMAGE_GENERATE" => T("tool_image_generation_failed"),
                "SHELL_EXECUTE" => T("tool_shell_failed"),
                "SHELL_JOB_GET" or "SHELL_JOB_WAIT" => T("tool_shell_job_read_failed"),
                "SHELL_JOB_STOP" => T("tool_shell_job_stop_failed"),
                "MCP_LIST" => T("tool_list_mcp_servers_failed"),
                "MEMORY_LIST" or "SKILL_LIST" or "CONVERSATION_LIST" or "SHELL_LIST" or "SHELL_JOB_LIST" or
                    "TASK_LIST" or "SUBAGENT_LIST" => T("tool_list_failed_default"),
                "LOOP_START" => T("tool_loop_start_failed"),
                "LOOP_STATUS" => T("tool_read_failed_default"),
                "LOOP_STOP" => T("tool_loop_stop_failed"),
                "ASK_USER" => T("tool_ask_user_failed"),
                "TODO_READ" => T("tool_read_failed_default"),
                "TODO_UPDATE" => T("tool_update_failed_default"),
                "SUBAGENT_SPAWN" => T("tool_create_failed_default"),
                _ => T("tool_call_failed")
            };
        }

        private string Active() =>
            p.Kind switch
            {
                "PHONE" => T("phone_running_" + p.Name[6..]),
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_reading_active_memory"),
                "MEMORY_READ" or "SKILL_READ" when p.Count > 1 => T("tool_reading_files_count", p.Count),
                "MEMORY_LIST" => T("tool_looking_up_memories"),
                "MEMORY_READ" => Target("tool_reading_memory", "tool_progress_reading"),
                "MEMORY_CREATE" => Target("tool_saving_memory", "tool_progress_saving"),
                "MEMORY_EDIT" => Target("tool_updating_memory", "tool_progress_updating"),
                "MEMORY_DELETE" => Target("tool_removing_memory", "tool_progress_removing"),
                "MEMORY_UPDATE_ACTIVE" => T("tool_updating_active"),
                "SKILL_LIST" => T("tool_listing_skills"),
                "SKILL_READ" => Target("tool_reading_skill_subject", "tool_progress_reading"),
                "SKILL_CREATE" => Target("tool_creating_skill_subject", "tool_progress_creating"),
                "SKILL_EDIT" => Target("tool_editing_skill_subject", "tool_progress_editing"),
                "SKILL_DELETE" => Target("tool_deleting_skill_subject", "tool_progress_deleting"),
                "WEB_SEARCH" => Target("tool_searching_web", "tool_progress_searching"),
                "WEB_FETCH" => Target("tool_web_fetching", "tool_progress_fetching"),
                "CONVERSATION_SEARCH" => Target("tool_searching_for", "tool_progress_searching"),
                "CONVERSATION_LIST" => T("tool_listing_conversations"),
                "CONVERSATION_READ" => Target("tool_reading_conversation_subject", "tool_progress_reading"),
                "SHELL_LIST" => T("tool_listing_shells"),
                "SHELL_EXECUTE" => Target("tool_executing_shell", "tool_progress_executing"),
                "SHELL_JOB_LIST" => T("tool_listing_shell_jobs"),
                "SHELL_JOB_WAIT" => Target("tool_waiting_shell_job", "tool_waiting_shell_job_default"),
                "SHELL_JOB_GET" => Target("tool_reading_shell_job", "tool_progress_reading"),
                "SHELL_JOB_STOP" => Target("tool_stopping_shell_job", "tool_progress_stopping"),
                "FILE_READ" => Target("tool_reading_file", "tool_progress_reading"),
                "FILE_WRITE" => Target("tool_writing_file", "tool_progress_writing"),
                "FILE_EDIT" => Target("tool_editing_file", "tool_progress_editing"),
                "FILE_GLOB" => Target("tool_finding_files", "tool_progress_finding"),
                "FILE_GREP" => Target("tool_searching_file", "tool_progress_searching"),
                "IMAGE_VIEW" => Target("tool_viewing_image", "tool_progress_viewing"),
                "IMAGE_GENERATE" => Target("tool_generating_image_subject", "tool_progress_generating"),
                "TASK_CREATE" => Target("tool_creating_task_subject", "tool_progress_creating"),
                "TASK_LIST" => T("tool_listing_tasks"),
                "TASK_DELETE" => Target("tool_deleting_task_subject", "tool_progress_deleting"),
                "LOOP_START" => T("tool_progress_starting"),
                "LOOP_STATUS" => T("tool_progress_reading"),
                "LOOP_STOP" => T("tool_progress_stopping"),
                "ASK_USER" => T("tool_waiting_for_answers"),
                "TODO_READ" => T("tool_reading_todo"),
                "TODO_UPDATE" => T("tool_updating_todo"),
                "SUBAGENT_SPAWN" => T("tool_spawning_agent"),
                "SUBAGENT_SEND" => T("tool_sending_agent_message"),
                "SUBAGENT_WAIT" => T("tool_waiting_agents"),
                "SUBAGENT_LIST" => T("tool_listing_agents"),
                "SUBAGENT_STOP" => T("tool_stopping_agent"),
                "SUBAGENT_DELETE" => T("tool_deleting_agent"),
                "MCP_LIST" => T("tool_listing_mcp_servers"),
                "MCP_SEARCH" => Target("tool_searching_mcp_tools_for", "tool_searching_mcp_tools"),
                _ => T("tool_calling_ellipsis")
            };

        private string Empty() =>
            p.Kind switch
            {
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_empty"),
                "MEMORY_READ" or "SKILL_READ" => Target("tool_read_file_empty", "tool_read_content_empty"),
                "CONVERSATION_READ" => T("tool_read_conversation_empty"),
                "MCP_LIST" => T("tool_no_mcp_servers_returned"),
                "MCP_SEARCH" => T("tool_no_mcp_tools"),
                "MEMORY_LIST" => T("tool_no_memories"),
                "SKILL_LIST" => T("tool_no_skills"),
                "WEB_SEARCH" => Target("tool_web_search_no_result", "tool_web_search_no_result_default"),
                "CONVERSATION_SEARCH" => Target("tool_conversation_search_no_result", "tool_conversation_search_no_result_default"),
                "CONVERSATION_LIST" => T("tool_listed_no_conversations"),
                "SHELL_LIST" => T("tool_no_shells"),
                "SHELL_JOB_LIST" => T("tool_no_shell_jobs"),
                "FILE_READ" => Target("tool_read_file_empty", "tool_read_file_empty_default"),
                "FILE_GLOB" => T("tool_found_no_files"),
                "FILE_GREP" => T("tool_found_no_matches"),
                "TASK_LIST" => T("tool_no_tasks"),
                "TODO_READ" => T("tool_todo_empty"),
                "SUBAGENT_LIST" => T("tool_agents_empty"),
                "SUBAGENT_WAIT" => T("tool_agent_results_empty"),
                _ => Summary(p with { State = "COMPLETED" }, language)
            };


        private string Completed() =>
            p.Kind switch
            {
                "PHONE" => T("phone_done_" + p.Name[6..]),
                "MEMORY_READ" when p.Name == "active_memory_read" => T("tool_read_active_memory_success"),
                "MEMORY_READ" or "SKILL_READ" when p.Count > 1 => T("tool_read_files_count", p.Count),
                "WEB_SEARCH" => p.Count == null ? T("tool_web_search_done_default") :
                    subject == null ? T("tool_web_search_result_count", p.Count) : T("tool_web_search_done", p.Count, subject),
                "CONVERSATION_SEARCH" => p.Count == null ? T("tool_conversation_search_done_no_count") :
                    subject == null ? T("tool_conversation_search_done_default", p.Count) :
                        T("tool_conversation_search_done_for", p.Count, subject),
                "LOOP_STOP" => T(p.Outcome == "already_stopped" ? "tool_loop_already_stopped" : "tool_stopped_loop"),
                "SHELL_EXECUTE" => p.ExitCode != null ? T("tool_shell_returned_code", p.ExitCode) :
                    T("tool_shell_execution_completed"),
                "ASK_USER" => p.Outcome switch
                {
                    "queued" => Count("tool_questions_queued", "tool_questions_asked"),
                    "answered" => T("tool_questions_answered", 1),
                    "skipped" => T("tool_questions_skipped", 1),
                    "answers" when p.AnsweredCount != null && p.Count != null => p.AnsweredCount == p.Count
                        ? T("tool_questions_answered", p.Count)
                        : p.AnsweredCount == 0 ? T("tool_questions_skipped", p.Count)
                        : T("tool_questions_mixed", p.AnsweredCount, p.Count),
                    _ => T("tool_questions_asked")
                },
                "MEMORY_LIST" => Count("tool_lookup_count", "tool_listed_memories_default"),
                "SKILL_LIST" => Count("tool_listed_skills", "tool_listed_skills_default"),
                "SKILL_READ" => Target("tool_read_skill_done", "tool_read_skill_done_default"),
                "SKILL_CREATE" => Target("tool_created_skill", "tool_created_skill_default"),
                "SKILL_EDIT" => Target("tool_edited_skill", "tool_edited_skill_default"),
                "SKILL_DELETE" => Target("tool_deleted_skill", "tool_deleted_skill_default"),
                "MEMORY_READ" => Target("tool_read_memory_name", "tool_read_memory_success"),
                "MEMORY_CREATE" => Target("tool_save_memory_name", "tool_save_memory_default"),
                "MEMORY_EDIT" => Target("tool_edit_memory_name", "tool_edit_memory_default"),
                "MEMORY_DELETE" => Target("tool_delete_memory_name", "tool_delete_memory_default"),
                "MEMORY_UPDATE_ACTIVE" => T("tool_update_active_default"),
                "WEB_FETCH" => Target("tool_web_fetch_done", "tool_web_fetch_done_default"),
                "CONVERSATION_LIST" => Count("tool_listed_conversations", "tool_listed_conversations_default"),
                "CONVERSATION_READ" => Target("tool_read_conversation_done", "tool_read_conversation_done_default"),
                "SHELL_LIST" => Count("tool_shell_list_count", "tool_listed_shells_default"),
                "SHELL_JOB_LIST" => Count("tool_shell_job_count", "tool_listed_shell_jobs_default"),
                "SHELL_JOB_WAIT" => Target("tool_waited_shell_job", "tool_waited_shell_job_default"),
                "SHELL_JOB_GET" => Target("tool_shell_job_status", "tool_shell_job_read_default"),
                "SHELL_JOB_STOP" => Target("tool_stopped_shell_job", "tool_shell_job_stopped_default"),
                "FILE_READ" => Target("tool_read_file_done", "tool_read_file_done_default"),
                "FILE_WRITE" => Target("tool_wrote_file", "tool_wrote_file_default"),
                "FILE_EDIT" => Target("tool_edited_file", "tool_edited_file_default"),
                "FILE_GLOB" => Count("tool_found_files", "tool_found_files_default"),
                "FILE_GREP" => Count("tool_searched_file", "tool_found_matches_default"),
                "IMAGE_VIEW" => Target("tool_viewed_image", "tool_viewed_image_default"),
                "IMAGE_GENERATE" => T("tool_generated_image"),
                "TASK_CREATE" => Target("tool_created_task_subject", "tool_created_task"),
                "TASK_LIST" => Count("tool_listed_task_count", "tool_listed_tasks"),
                "TASK_DELETE" => Target("tool_deleted_task_subject", "tool_deleted_task"),
                "LOOP_STATUS" => T("tool_loop_status"),
                "LOOP_START" => T("tool_started_loop"),
                "TODO_READ" => T("tool_read_todo_done"),
                "TODO_UPDATE" => T("tool_updated_todo"),
                "SUBAGENT_SPAWN" => T("tool_spawned_agent"),
                "SUBAGENT_SEND" => T("tool_queued_agent_message"),
                "SUBAGENT_WAIT" => T("tool_waited_agents"),
                "SUBAGENT_LIST" => T("tool_listed_agents"),
                "SUBAGENT_STOP" => T("tool_stopped_agent"),
                "SUBAGENT_DELETE" => T("tool_deleted_agent"),
                "MCP_LIST" => Count("tool_listed_mcp_servers", "tool_listed_mcp_servers_default"),
                "MCP_SEARCH" => Count("tool_found_mcp_tools", "tool_searched_mcp_tools"),
                _ => T("tool_done")
            };
    }

    public static string ShellExecutionSummary(JsonElement segment, string language) =>
        ShellExecutionSummary(Resolve(segment), language);

    public static string ShellExecutionSummary(Presentation p, string language)
    {
        if (p.IsActive) return ToolStrings.Get(language, "tool_state_executing");
        if (p.State is "BACKGROUND_RUNNING" or "STOPPED" or "TIMED_OUT") return Summary(p, language);
        if (p.ExitCode != null) return ToolStrings.Get(language, "tool_shell_detail_returned_code", p.ExitCode);
        return ToolStrings.Get(language, p.State == "FAILED" ? "tool_state_failed" : "tool_shell_detail_executed");
    }

    internal static string? FailureReason(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var reason = Regex.Replace(message.Trim(), @"^(?:Error executing tool '[^']+':\s*)?(?:Error:\s*)?",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        reason = Regex.Replace(reason, @"\s+", " ").Trim();
        if (reason.EndsWith('.')) reason = reason[..^1];
        if (reason.Length == 0 || reason.Equals("error", StringComparison.OrdinalIgnoreCase)) return null;
        string first = reason.Split(' ', 2)[0];
        if (first.All(char.IsLetter) && !first.Skip(1).Any(char.IsUpper))
            reason = char.ToUpperInvariant(reason[0]) + reason[1..];
        return reason.Length <= 160 ? reason : reason[..(char.IsHighSurrogate(reason[158]) ? 158 : 159)] + "…";
    }
}
