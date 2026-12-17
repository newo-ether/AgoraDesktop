using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// The assistant segment keeps the structured response. The paired tool role carries
// the same result in the unescaped, line-oriented format used by Android.
internal static class ShellToolText
{
    internal static string Render(string name, string arguments, string result)
    {
        string tool = BuiltInToolNames.Canonical(name);
        if (tool is not ("shell_exec" or "shell_job_get" or "shell_job_wait" or "shell_job_stop" or "file_read" or
            "file_write" or "file_transfer" or "file_edit" or "file_multi_edit" or "file_glob" or "file_grep"))
            return result;
        try
        {
            if (JsonNode.Parse(result) is not JsonObject fields || JsonNode.Parse(arguments) is not JsonObject args) return result;
            if (fields["error"] is null)
            {
                if (tool is "file_glob" or "file_grep") return Search(tool, args, fields);
                if (tool is "file_edit" or "file_multi_edit") return Edit(fields);
            }
            return Generic(tool, args, fields);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        { return result; }
    }

    private static string Header(JsonNode? value)
    {
        string text = value?.ToString() ?? "";
        return text.Contains('\n') || text.Contains('\r') ? JsonSerializer.Serialize(text) : text;
    }

    private static string Generic(string name, JsonObject args, JsonObject obj)
    {
        var fields = new Dictionary<string, JsonNode?>();
        void Add(JsonObject node)
        {
            foreach (var (key, value) in node)
                if (key == "result" && value is JsonObject nested) Add(nested);
                else fields.TryAdd(key, value);
        }
        Add(obj);
        var header = new StringBuilder();
        string? body = null, source = null;
        foreach (string key in new[] { "output", "content", "result_raw" })
        {
            if (!fields.Remove(key, out var value) || body is not null || value?.GetValueKind() != JsonValueKind.String) continue;
            body = value.GetValue<string>();
            source = key;
        }
        foreach (var (key, value) in fields)
        {
            if (key is "type" or "command" or "durable" or "created_at" or "started_at" or "finished_at" or "output_bytes" or "workdir") continue;
            if (name == "file_read")
            {
                if (key is "limit" or "returned_bytes" or "has_more") continue;
                if (fields.ContainsKey("start_line") && key is "offset" or "next_offset" or "lines") continue;
                if (key.StartsWith("next_") && obj["truncated"]?.GetValue<bool>() != true) continue;
                if (key == "long_lines_clipped_at_chars" && value?.ToString() == "0") continue;
            }
            if (value is null or JsonArray { Count: 0 } || value.GetValueKind() == JsonValueKind.False) continue;
            string text = Header(value);
            if (text.Length > 0) header.Append(key).Append(": ").Append(text).Append('\n');
        }
        if (body is null) return header.Length == 0 ? "ok" : header.ToString().TrimEnd();
        if (body.Length == 0) body = $"(no {source})";
        if (name is "shell_exec" or "shell_job_get" or "shell_job_wait")
        {
            int head = Math.Max(0, args["head_lines"]?.GetValue<int>() ?? 0);
            int tail = Math.Max(0, args["tail_lines"]?.GetValue<int>() ?? 0);
            if (head > 0 || tail > 0)
            {
                var lines = (body.EndsWith('\n') ? body[..^1] : body).Split('\n');
                if ((long)head + tail < lines.Length)
                {
                    int omitted = lines.Length - head - tail;
                    if (head > 0) header.Append($"output_head_lines: first {head} of {lines.Length}\n");
                    if (tail > 0) header.Append($"output_tail_lines: last {tail} of {lines.Length}\n");
                    header.Append($"output_omitted_lines: {omitted}\n");
                    body = string.Join("\n", lines.Take(head).Append($"... ({omitted} lines omitted) ...").Concat(lines.TakeLast(tail)));
                }
            }
        }
        return header.Length == 0 ? body : header.Append('\n').Append(body).ToString();
    }

    private static string Edit(JsonObject fields)
    {
        var result = new StringBuilder("edited: ").Append(Header(fields["path"])).Append('\n');
        foreach (string key in new[] { "server", "replaced", "edits", "sha256", "snippets_truncated" })
            if (fields[key] is { } value && value.GetValueKind() != JsonValueKind.False)
                result.Append(key).Append(": ").Append(Header(value)).Append('\n');
        bool first = true;
        foreach (var item in fields["snippets"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            int line = item["start_line"]?.GetValue<int>() ?? 1;
            result.Append(first ? "\n" : "...\n");
            first = false;
            foreach (var value in item["lines"]?.AsArray() ?? [])
                result.Append((line++).ToString().PadLeft(6)).Append('\t').Append(value?.ToString()).Append('\n');
        }
        return result.ToString().TrimEnd('\n');
    }

    private static string Search(string name, JsonObject args, JsonObject obj)
    {
        string root = (args["path"]?.ToString() ?? "").TrimEnd('/', '\\');
        bool shortened = false;
        string PathOf(JsonNode? field)
        {
            string path = field?.ToString() ?? "";
            if (root.Length == 0 || path.Length <= root.Length + 1 || !path.StartsWith(root, StringComparison.Ordinal) ||
                path[root.Length] is not ('/' or '\\')) return path;
            shortened = true;
            return path[(root.Length + 1)..];
        }
        var body = new StringBuilder();
        if (name == "file_glob")
        {
            foreach (var path in obj["files"]?.AsArray() ?? []) body.Append(PathOf(path)).Append('\n');
            if (body.Length == 0) body.Append("(no files)");
        }
        else
        {
            foreach (var match in obj["matches"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                string path = PathOf(match["path"]);
                int number = match["line"]?.GetValue<int>() ?? 0;
                var before = match["before"]?.AsArray() ?? new JsonArray();
                var after = match["after"]?.AsArray() ?? new JsonArray();
                if (body.Length > 0 && before.Count + after.Count > 0) body.Append("--\n");
                int i = number - before.Count;
                foreach (var value in before) body.Append($"{path}-{i++}-{value}\n");
                body.Append($"{path}:{number}:{match["content"]}\n");
                foreach (var value in after) body.Append($"{path}-{++i}-{value}\n");
            }
            if (body.Length == 0) body.Append("(no matches)");
        }
        var header = new StringBuilder();
        if (shortened) header.Append("root: ").Append(root).Append('\n');
        if (obj["truncated"]?.GetValue<bool>() == true) header.Append("truncated: true\n");
        if (obj["skipped_large_files"] is { } skipped) header.Append("skipped_large_files: ").Append(skipped.ToString()).Append('\n');
        if (obj["warning"] is { } warning) header.Append("warning: ").Append(Header(warning)).Append('\n');
        if (header.Length > 0) header.Append('\n');
        return header.Append(body).ToString().TrimEnd('\n');
    }
}
