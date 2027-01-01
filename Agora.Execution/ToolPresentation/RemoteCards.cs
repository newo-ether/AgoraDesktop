using static Agora.Execution.ToolLabelValues;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

// Display-only projection of Agora's bundled remote router. No execution or account access.
internal static class RemoteCards
{
    internal const string Search = "remote_search_tools", Call = "remote_call_tool";

    internal static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
    {
        "list_devices", "list_harnesses", "list_conversations", "get_conversation",
        "read_messages", "send_message", "stop_turn", "get_operation"
    };

    internal static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    {
        "disabled", "invalid_context", "result_too_large", "not_authorized", "offline", "stale_target", "busy", "confirmation_denied", "confirmation_expired",
        "duplicate_pending", "invalid_arguments", "not_found", "operation_expired", "stale_cursor", "stale_turn",
        "temporarily_unavailable", "unsupported"
    };

    private static string? Prefix(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw[..Math.Min(4096, raw.Length)]), false, default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            string? name = null;
            while (reader.Read())
            {
                if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName ||
                    !reader.ValueTextEquals("name"u8)) continue;
                if (name != null || !reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                name = reader.GetString();
            }
            return name;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal static string? Operation(JsonElement segment, string name, string? raw, JsonElement parsed)
    {
        if (name is not (Call or Search) || Text(segment, "remoteToolSource") is not (null or "agora-desktop")) return null;
        if (name == Search) return "search";
        var stored = Text(segment, "toolDisplayName");
        if (stored != null && Actions.Contains(stored)) return stored;
        var id = parsed.ValueKind == JsonValueKind.Object ? Text(parsed, "name") : Prefix(raw);
        return id != null && Actions.Contains(id) ? id : "call";
    }

    internal static string? Title(JsonElement segment, string name, string? raw, string language)
    {
        var key = Operation(segment, name, raw, default);
        if (key == "call" && (Payload(segment, "toolResult") != null || Payload(segment, "toolStructuredResult") != null))
            key = Operation(segment, name, raw, Parse(raw));
        return key == null ? null : ToolStrings.Get(language, "remote_card_" + key);
    }

    private static readonly Regex UnsafeText = new(
        @"(?i)(?:\b(?:authorization|bearer|password|secret|api[_-]?key|access[_-]?token|exception|stacktrace)\b|https?://|[{}]|sk-[\w-]+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? Failure(Presentation p, string language, bool detail)
    {
        if (p.Name is not (Search or Call) || p.Operation == null) return null;
        string T(string key) => ToolStrings.Get(language, "remote_card_" + key);
        var error = Field(p.Result, "ok").ValueKind == JsonValueKind.False ? Field(p.Result, "error") : default;
        var code = Text(error, "code");
        if (code != null && !Regex.IsMatch(code, @"\A[A-Za-z0-9_.-]{1,80}\z")) code = null;
        string? known = code != null && Codes.Contains(code) ? T("error_" + code) : null;
        var hint = Text(error, "next");
        var recovery = hint is "refresh" or "ask_user" or "check_operation" ? T("error_" + hint) : null;
        var message = NotBlank(Text(error, "message")) ?? NotBlank(Text(p.Result, "message")) ??
            NotBlank(Text(p.Result, "error"))?.Replace('_', ' ') ??
            (p.Result.ValueKind == JsonValueKind.Object || p.ErrorMessage == p.RawArguments ? null : p.ErrorMessage);
        if (message != null && (UnsafeText.IsMatch(message) ||
            known != null && message == "Remote: " + code!.Replace('_', ' ') + ".")) message = null;
        var fallback = T("failed_" + p.Operation);
        if (detail)
            return NotBlank(string.Join("\n", new[] { known, message, code, recovery }.OfType<string>().Distinct())) ?? fallback;
        var reason = known ?? message ?? code?.Replace('_', ' ') ?? fallback;
        return ToolLabels.FailureReason(recovery == null ? reason : $"{reason} · {recovery}") ?? fallback;
    }

    internal static string? Summary(Presentation p, string language)
    {
        if (p.Name is not (Search or Call) || p.Operation is not { } key) return null;
        string T(string id, params object[] args) => ToolStrings.Get(language, "remote_card_" + id, args);
        if (p.State == "FAILED") return Failure(p, language, false);
        if (p.State == "STOPPED") return T("stopped_" + key);
        if (p.IsActive) return T("active_" + key);
        if (p.State is "TIMED_OUT" or "BACKGROUND_RUNNING") return null;
        var data = Field(p.Result, "data");
        if (key is "search" or "list_devices" or "list_harnesses" or "list_conversations" or "read_messages")
            return Size(data, key == "search" ? "tools" : "items") switch
            {
                null => T("unknown_" + key),
                0 => T("empty_" + key),
                int n => T("count_" + key, n)
            };
        var action = key == "get_operation" ? Text(data, "action") : key;
        var status = Text(data, "status");
        return (action, status) switch
        {
            ("get_conversation", "idle" or "running" or "waiting_input" or "compacting") or
            ("send_message", "pending" or "submitted" or "queued" or "delivered" or "rejected") or
            ("stop_turn", "pending" or "stop_requested" or "stopped" or "finished" or "rejected") => T("status_" + status),
            ("get_conversation", _) => T("status_unknown"),
            ("call", _) => T("done_call"),
            _ => T("status_unconfirmed")
        };
    }
}
