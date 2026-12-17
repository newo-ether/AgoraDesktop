using System.Text.Json;

namespace Agora.Execution;

public static partial class ToolLabels
{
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
}
