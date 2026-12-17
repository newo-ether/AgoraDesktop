using System.Text.Json;
using System.Text.RegularExpressions;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

public static partial class ToolDetails
{
    // Imported Filo, Claude and Codex calls have provider-owned envelopes. Only consume fields
    // represented by a typed view. Preserve the source document when decoding is ambiguous.
    private static DetailView UnknownRemote(Presentation p, string language)
    {
        string Summary() => ToolLabels.Summary(p, language);
        object body = (p.RawResult ?? p.LiveOutput) is { } raw ? Documents([raw], language)
            : p.State switch
            {
                "STOPPED" => new { type = "stopped", text = Summary() },
                "FAILED" => new { type = "failed", text = Summary() },
                "EMPTY" or "COMPLETED" => Muted(Summary()),
                _ => new { type = "active", text = Summary() }
            };
        return new("UNKNOWN", body, p.RawArguments, null, []);
    }

    private static DetailView? Remote(Presentation p, string source, string language)
    {
        if (source is not ("filo" or "codex-desktop" or "codex-cli" or "claude-desktop" or "claude-cli"))
            return null;
        var tool = p.Name.StartsWith("functions.", StringComparison.Ordinal) || p.Name.StartsWith("functions/", StringComparison.Ordinal)
            ? p.Name[10..] : p.Name;
        if (p.State == "STOPPED" || p.State == "FAILED" && p.Kind != "SHELL_EXECUTE") return null;
        var args = Decode(p.RawArguments);
        if (args.ValueKind != JsonValueKind.Object)
        {
            if (tool != "apply_patch") return null;
            args = JsonSerializer.SerializeToElement(new { patch = args.ValueKind == JsonValueKind.String ? args.GetString() : p.RawArguments });
        }
        var raw = p.RawResult ?? p.LiveOutput;
        var result = Decode(raw);
        bool malformed = result.ValueKind == JsonValueKind.Undefined && raw?.TrimStart().FirstOrDefault() is '{' or '[';
        var extra = new List<string>();
        var keys = new List<string>();
        string? Take(string key)
        {
            var text = Text(args, key);
            if (text != null) keys.Add(key);
            return text;
        }
        string? Path() => NonBlank(Take("file_path") ?? Take("path"));
        void Save(string? text) { if (!string.IsNullOrWhiteSpace(text)) extra.Add(text); }
        DetailView View(string kind, object body, object? code = null) =>
            new(kind, body, Without(args, keys.ToArray()), code, extra);
        DetailView? Pending(string kind) =>
            p.IsActive ? View(kind, new { type = "active", text = ToolLabels.Summary(p, language) }) : null;

        if (p.Kind == "SHELL_EXECUTE")
        {
            var key = Field(args, "command").ValueKind == JsonValueKind.Undefined ? "cmd" : "command";
            string? command = Take(key);
            if (command == null)
            {
                var array = ArrayItems(Field(args, key)).ToArray();
                if (array.Length == 0 || array.Any(v => v.ValueKind != JsonValueKind.String)) return null;
                static string Quote(string arg) => arg.Any(char.IsWhiteSpace) ? "\"" + arg.Replace("\"", "\\\"") + "\"" : arg;
                command = string.Join(' ', array.Select(v => Quote(v.GetString()!)));
                Save(JsonSerializer.Serialize(new Dictionary<string, JsonElement> { [key] = Field(args, key) }));
                keys.Add(key);
            }
            if (malformed || Flag(result, "isError") || Flag(result, "failed") || Flag(result, "is_error") ||
                Field(result, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return null;
            var output = RemoteOutput(result, raw, extra, out int? exit);
            if (output == null && raw != null && exit == null || p.State == "FAILED" && exit == null && tool != "PowerShell")
                return null;
            return View("SHELL_EXECUTE", new
            {
                type = "shell",
                status = exit == null ? ToolLabels.ShellExecutionSummary(p, language)
                    : ToolStrings.Get(language, "tool_shell_detail_returned_code", exit.Value),
                device = p.Device ?? ToolStrings.Get(language, "tool_unknown_device"),
                output = output ?? (p.IsActive ? null : ToolStrings.Get(language, "tool_no_output"))
            }, new { name = key, text = command });
        }

        switch (tool)
        {
            case "Read" or "file_read" or "read_file":
                if (Path() is not { } read || malformed || Text(result, "path") is { } other && other != read) return null;
                if (raw == null) return Pending("FILE_READ");
                if (result.ValueKind is JsonValueKind.Array or JsonValueKind.Object) Save(raw);
                string text = RemoteText(result) ?? raw;
                var rows = RemoteLines(text);
                return View("FILE_READ", FileBody(read, null, rows == null ? text : string.Join('\n', rows.Select(r => r.Text)),
                    rows, null, language, true));
            case "Write" or "write_file" or "file_write":
                if (Path() is not { } write || Take("content") is not { } content) return null;
                Save(raw);
                return View("FILE_WRITE", FileBody(write, null, content, Numbered(content), null, language, true));
            case "Edit" or "MultiEdit" or "file_edit" or "file_multi_edit" or "apply_patch":
                EditBody? edit;
                if (tool == "apply_patch" || Field(args, "changes").ValueKind == JsonValueKind.Array)
                {
                    var changes = Field(args, "changes");
                    var files = tool == "apply_patch" ? Patch(Take("patch") ?? Take("input"), language) : Changes(changes, language);
                    if (files == null || files.Count == 0) return null;
                    if (tool != "apply_patch")
                    {
                        keys.Add("changes");
                        if (Field(result, "changes") is { ValueKind: JsonValueKind.Array } returned &&
                            JsonElement.DeepEquals(changes, returned)) raw = Without(result, "changes");
                    }
                    edit = new(null, null, ToolStrings.Get(language, "tool_edit_replace_all"), [], ToolLabels.Summary(p, language), files);
                }
                else
                {
                    if (Path() is not { } path) return null;
                    var edits = Field(args, "edits");
                    if (edits.ValueKind == JsonValueKind.Array)
                    {
                        keys.Add("edits");
                        if (ArrayItems(edits).Any(i => i.ValueKind == JsonValueKind.Object &&
                            i.EnumerateObject().Any(e => e.Name is not ("old_string" or "new_string" or "replace_all"))))
                            Save(args.GetRawText());
                    }
                    else keys.AddRange(["old_string", "new_string", "replace_all"]);
                    edit = Edit(p with { Kind = "FILE_EDIT" }, args, language);
                    if (edit == null) return null;
                    edit = edit with { Path = SplitPath(path), EditCount = null };
                }
                Save(raw);
                return View("FILE_EDIT", edit);
            case "Glob" or "LS" or "file_glob" or "list_dir":
                if (Text(args, tool is "Glob" or "file_glob" ? "pattern" : "path") == null || malformed) return null;
                if (raw == null) return Pending("FILE_GLOB");
                var entries = result.ValueKind == JsonValueKind.Array ? result : Field(result, "files");
                string[] paths;
                if (entries.ValueKind == JsonValueKind.Array)
                {
                    if (ArrayItems(entries).Any(item => item.ValueKind != JsonValueKind.String)) return null;
                    paths = ArrayItems(entries).Select(item => item.GetString()!).ToArray();
                    Save(raw);
                }
                else if (result.ValueKind == JsonValueKind.Object) return null;
                else paths = raw.Replace("\r\n", "\n").Split('\n').Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                return View("FILE_GLOB", paths.Length == 0 ? Muted(ToolStrings.Get(language, "tool_found_no_files"))
                    : new { type = "paths", values = paths.Select(path => SplitPath(path)) });
            case "Grep" or "file_grep":
                if (Text(args, "pattern") == null || malformed) return null;
                if (raw == null) return Pending("FILE_GREP");
                var matches = Field(result, "matches");
                if (result.ValueKind == JsonValueKind.Object)
                {
                    if (matches.ValueKind != JsonValueKind.Array || ArrayItems(matches).Any(item =>
                        NonBlank(Text(item, "path")) == null || Text(item, "content") == null ||
                        item.EnumerateObject().Any(e => e.Name is not ("path" or "line" or "content" or "before" or "after")))) return null;
                    Save(Without(result, "matches"));
                }
                else
                {
                    var items = new List<object>();
                    foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var parts = Regex.Match(line, @"^(.*?):(\d+):(.*)$");
                        if (!int.TryParse(parts.Groups[2].Value, out int number) || number <= 0) return null;
                        items.Add(new { path = parts.Groups[1].Value, line = number, content = parts.Groups[3].Value });
                    }
                    matches = JsonSerializer.SerializeToElement(items);
                }
                var groups = Grep(matches, args, language);
                return View("FILE_GREP", groups.Length == 0 ? Muted(ToolStrings.Get(language, "tool_found_no_matches"))
                    : new { type = "grep", groups });
            case "web_search" or "WebSearch":
                if (Text(args, "query") == null && Field(args, "action").ValueKind != JsonValueKind.Object) return null;
                if (raw == null) return Pending("WEB_SEARCH");
                if (Field(result, "results").ValueKind != JsonValueKind.Array) return null;
                foreach (var item in ArrayItems(Field(result, "results")))
                {
                    if (Text(item, "title") == null || Text(item, "url") == null ||
                        item.EnumerateObject().Any(e => e.Name is not ("title" or "url" or "snippet" or "description"))) return null;
                    if (Text(item, "snippet") != null && Text(item, "description") != null) Save(item.GetRawText());
                }
                Save(Without(result, "results"));
                return View("WEB_SEARCH", Search(p with { Result = result }, language));
            case "WebFetch" or "web_fetch":
                if (Text(args, "url") == null) return null;
                return raw == null ? Pending("WEB_FETCH") : View("WEB_FETCH", FileBody(null, null, raw, null, null, language, true));
            default:
                return null;
        }
    }

    private static JsonElement Decode(string? raw)
    {
        var value = Parse(raw);
        for (int i = 0; i < 4 && value.ValueKind == JsonValueKind.String; i++)
        {
            var text = value.GetString()!;
            if (text.TrimStart().FirstOrDefault() is not ('{' or '[' or '"')) break;
            var inner = Parse(text);
            if (inner.ValueKind == JsonValueKind.Undefined) break;
            value = inner;
        }
        return value;
    }

    private static string? RemoteText(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.String) return node.GetString();
        if (node.ValueKind == JsonValueKind.Object)
            return RemoteText(Field(node, "content")) ?? RemoteText(Field(node, "text")) ?? RemoteText(Field(node, "output"));
        if (node.ValueKind != JsonValueKind.Array) return null;
        var lines = new List<string>();
        foreach (var block in ArrayItems(node))
        {
            if (block.ValueKind == JsonValueKind.String) lines.Add(block.GetString()!);
            else if (Text(block, "type") is "text" or "input_text" or "output_text" or "inputText" &&
                Text(block, "text") is { } text) lines.Add(text);
            else return null;
        }
        return string.Join('\n', lines);
    }

    private static string? RemoteOutput(JsonElement result, string? raw, List<string> extra, out int? exit)
    {
        exit = null;
        if (result.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            var literal = RemoteText(result) ?? raw;
            if (literal == null) return null;
            var match = Regex.Match(literal, @"(?s)^(.*?Process exited with code (-?\d+)\r?\n(?:[^\n]*\n)?Output:\r?\n)(.*)$",
                RegexOptions.NonBacktracking);
            if (!match.Success) return literal;
            if (int.TryParse(match.Groups[2].Value, out int code)) exit = code;
            extra.Add(match.Groups[1].Value);
            return match.Groups[3].Value;
        }
        string[] keys = ["output", "aggregatedOutput", "aggregated_output", "stdout", "stderr"];
        bool HasOutput(string key) => Field(result, key).ValueKind != JsonValueKind.Undefined;
        if (!keys.Any(HasOutput) && !HasOutput("exit_code") && !HasOutput("exitCode"))
        {
            if (RemoteText(result) is not { } text) return null;
            if (raw != null) extra.Add(raw);
            result = Decode(text);
            if (result.ValueKind != JsonValueKind.Object) return text;
        }
        if (Flag(result, "failed") || Field(result, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return null;
        var exitKey = HasOutput("exit_code") ? "exit_code" : "exitCode";
        exit = Integer(result, exitKey);
        foreach (var key in keys)
        {
            var value = Field(result, key);
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (RemoteText(value) == null) { exit = null; return null; }
            if (value.ValueKind != JsonValueKind.String && raw != null && !extra.Contains(raw)) extra.Add(raw);
        }
        var selected = keys.Take(3).FirstOrDefault(k => RemoteText(Field(result, k)) != null);
        string? rest = selected == null ? Without(result, "stdout", "stderr", exitKey) : Without(result, selected, exitKey);
        if (rest != null) extra.Add(rest);
        return selected != null ? RemoteText(Field(result, selected)) : string.Join('\n',
            keys.Skip(3).Select(k => RemoteText(Field(result, k))).OfType<string>());
    }

    private static CodeRow[]? RemoteLines(string text)
    {
        var lines = new List<CodeRow>();
        if (text.EndsWith('\n')) text = text[..^1];
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line.TrimEnd('\r'), @"^\s*(\d+)(?:→|\t|[|] ?)(.*)$");
            if (!int.TryParse(m.Groups[1].Value, out int n) || n <= 0 || lines.Count > 0 && lines[^1].Number + 1 != n) return null;
            lines.Add(new(n, m.Groups[2].Value, false, []));
        }
        return lines.ToArray();
    }
}
