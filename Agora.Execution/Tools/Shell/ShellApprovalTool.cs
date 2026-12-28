using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Capture validated fields from this pending operation before the tool runs or
// mutates its argument object. Never look up a call by its position in history.
internal sealed record ShellApprovalTool(string Name, JsonElement Arguments)
{
    internal static ShellApprovalTool? Capture(string name, JsonObject input)
    {
        static JsonObject Select(JsonObject source, params string[] keys)
        {
            var result = new JsonObject();
            foreach (var key in keys)
                if (source[key] is JsonValue value) result[key] = value.DeepClone();
            return result;
        }

        var args = name switch
        {
            "shell_exec" => Select(input, "command", "description", "workdir", "background", "timeout_ms"),
            "file_write" => Select(input, "path", "description", "content", "expected_sha256"),
            "file_edit" => Select(input, "path", "description", "old_string", "new_string", "replace_all", "expected_sha256"),
            "file_multi_edit" => Select(input, "path", "description", "expected_sha256"),
            _ => null
        };
        if (args == null) return null;
        if (name == "file_multi_edit")
        {
            if (input["edits"] is not JsonArray { Count: > 0 } edits) return null;
            var rows = new JsonArray();
            foreach (var node in edits)
            {
                if (node is not JsonObject edit) return null;
                rows.Add(Select(edit, "old_string", "new_string", "replace_all"));
            }
            args["edits"] = rows;
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(args);
        // A very large write already has a full, human-readable summary.
        return data.Length <= 24_000 ? new(name, JsonSerializer.Deserialize<JsonElement>(data)) : null;
    }
}
