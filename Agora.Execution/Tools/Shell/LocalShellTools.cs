using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public static class LocalShellTools
{
    public static string ServerName => ExecutionPlatform.Current.LocalDevice;

    public static string FromLink(string relative) =>
        Path.DirectorySeparatorChar == '/' ? "/" + relative.TrimStart('/') : relative;

    internal static AgentToolRegistry Definitions(string[] names, string[] durable,
        Func<string, JsonElement, CancellationToken, ToolProgress?, Task<AgentToolResult>> run)
    {
        if (names.Length == 0) return new([]);
        var tools = new List<AgentTool>();
        void Tool(string name, string description, string fields, string required = "", bool standard = false)
        {
            var servers = standard ? durable : names;
            if (servers.Length == 0) return;
            var properties = new JsonObject();
            var mandatory = new JsonArray();
            foreach (string key in fields.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var prop = properties[key] = Field(key);
                if (key == "server")
                {
                    prop["description"] = servers.Length == 1
                        ? "Defaults to " + servers.Single() : "Select one of " + string.Join(", ", servers);
                    if (servers.Length != 1) mandatory.Add(key);
                }
            }
            foreach (string key in required.Split(' ', StringSplitOptions.RemoveEmptyEntries)) mandatory.Add(key);
            var json = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = mandatory,
                ["additionalProperties"] = false };
            tools.Add(new(name, description, new JsonObjectPayload(json.ToJsonString()), (a, _, token, progress) => run(name, a, token, progress)));
        }
        Tool("shell_list", "List available Shell devices: " + string.Join(", ", names), "description", "description");
        Tool("shell_exec", $"Run a command with up to 1 MiB output. {ServerName} uses {ExecutionPlatform.Current.ShellName} as the current user. " +
            $"On {ServerName} and Conch an expired foreground wait retains the job; use shell_job_wait. SSH has no background jobs.",
            "description command server timeout_ms workdir background head_lines tail_lines", "description command timeout_ms");
        Tool("shell_job_list", "List retained jobs, newest first. Default 10 per page, maximum 100.",
            "description server offset limit", "description", true);
        Tool("shell_job_get", "Read status and bounded output without waiting.",
            "description server job_id head_lines tail_lines", "description job_id", true);
        Tool("shell_job_wait", "Wait up to 295000 ms on the same job. Expiry does not restart or kill it.",
            "description server job_id timeout_ms head_lines tail_lines", "description job_id timeout_ms", true);
        Tool("shell_job_stop", "Stop a running job and its process tree.", "description server job_id", "description job_id", true);
        Tool("file_read", "Read UTF-8 by byte offset and limit (up to 1 MiB), or by 1-based start_line and max_lines (default 200, max 5000).",
            "path server offset limit start_line max_lines", "path");
        Tool("file_write", "Write UTF-8 text, up to 1 MiB.", "path server content expected_sha256", "path content");
        Tool("file_edit", "Replace one exact occurrence unless replace_all. LF/CRLF equivalent.",
            "path server old_string new_string replace_all expected_sha256", "path old_string new_string");
        Tool("file_multi_edit", "Apply 1 to 100 replacements in order and publish atomically only if every edit succeeds.",
            "path server edits expected_sha256", "path edits");
        Tool("file_glob", "List up to 1000 matching files. ** spans directories, depth 1 searches only the base, 0 is unlimited.",
            "pattern server path depth", "pattern");
        Tool("file_grep", "Search a file or directory for up to 500 regex matches. Skip files over 500 KiB. Context 0 to 10 lines.",
            "pattern server path glob case_insensitive context", "pattern");
        Tool("file_view_image", $"Load an image from {ServerName} or Conch as visual context.", "server path", "path", true);
        Tool("file_transfer", $"Copy one file up to 1 GiB between or within {ServerName} and Conch. Verify SHA-256. Parent must exist. SSH unsupported.",
            "source_server source_path destination_server destination_path overwrite",
            "source_server source_path destination_server destination_path", true);
        return new(tools);
    }

    private static JsonObject Field(string key)
    {
        if (key == "edits") return new JsonObject { ["type"] = "array", ["items"] = new JsonObject {
            ["type"] = "object", ["properties"] = new JsonObject { ["old_string"] = Field("old_string"),
                ["new_string"] = Field("new_string"), ["replace_all"] = Field("replace_all") },
            ["required"] = new JsonArray("old_string", "new_string") } };
        string type = key switch
        {
            "offset" or "limit" or "depth" or "start_line" or "max_lines" or "context" or "head_lines" or "tail_lines" or "timeout_ms" => "integer",
            "background" or "replace_all" or "case_insensitive" or "overwrite" => "boolean",
            _ => "string"
        };
        string? description = key switch
        {
            "description" => "Short summary of the Shell call (max 4 KiB UTF-8).",
            "workdir" => "Optional absolute working directory.",
            "timeout_ms" => "Wait budget in milliseconds.",
            "head_lines" => "Keep the first N output lines. Combine with tail_lines without duplicate overlap.",
            "tail_lines" => "Keep the last N output lines.",
            "expected_sha256" => "Optional expected SHA-256 hex. Nothing is written on mismatch.",
            "path" or "source_path" or "destination_path" => "Absolute path on that device.",
            "source_server" or "destination_server" => "Explicit server name from shell_list.",
            _ => null
        };
        var field = new JsonObject { ["type"] = type };
        if (description is not null) field["description"] = description;
        return field;
    }
}
