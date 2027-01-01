using static Agora.Execution.ToolDetailValues;
using System.Text;
using System.Text.RegularExpressions;
using static Agora.Execution.ToolEdits;
using System.Text.Json;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

/// <summary>
/// Shared desktop / browser projection of WebUiToolDetail. No execution or file access belongs
/// here. Image indices refer to the original segment, even when an empty artifact is skipped.
/// </summary>
public static class ToolDetails
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { MaxDepth = 256 };

    public static JsonElement Project(JsonElement segment, string language, Func<string?, bool>? isAvailable = null)
        => Project(segment, ToolLabels.Resolve(segment), language, isAvailable);

    internal static JsonElement Project(JsonElement segment, Presentation p, string language, Func<string?, bool>? isAvailable)
    {
        var view = Text(segment, "remoteToolSource") is { } source
            ? Remote(p, source, language) ?? UnknownRemote(p, language)
            : Native(p, language);
        var images = ArrayItems(Field(segment, "toolImages")).Select((item, index) => (item, index))
            .Where(x => NonBlank(Text(x.item, "path")) != null || Flag(x.item, "unavailable"))
            .Select(x => new
            {
                x.index, width = Integer(x.item, "width"), height = Integer(x.item, "height"),
                unavailable = Flag(x.item, "unavailable") || isAvailable?.Invoke(Text(x.item, "path")) == false
            });
        return JsonSerializer.SerializeToElement(new
        {
            view.Kind,
            argumentsLabel = ToolStrings.Get(language, "arguments_label"),
            resultLabel = ToolStrings.Get(language, "result_label"),
            arguments = Document(view.Arguments, language),
            codeArgument = view.Code,
            view.Device,
            searchProvider = view.SearchProvider == null ? null :
                ToolStrings.Get(language, "tool_search_provider", view.SearchProvider),
            view.Body,
            images,
            squareCrop = p.Kind == "IMAGE_GENERATE",
            imageLabel = ToolStrings.Get(language, "tool_view_image"),
            imageFailedLabel = ToolStrings.Get(language, "attachment_copy_failed_image"),
            supplemental = view.Extra.Select(v => ToolDocuments.Project(v, language))
        }, Wire);
    }

    private sealed record DetailView(string Kind, object Body, string? Arguments, object? Code, List<string> Extra,
        string? Device = null, string? SearchProvider = null);

    private static DetailView Native(Presentation p, string language)
    {
        var device = NonBlank(p.Device);
        var args = p.Arguments;
        if (args.ValueKind != JsonValueKind.Object && p.Kind == "SHELL_EXECUTE" && p.RawArguments is { Length: <= 98304 })
            args = Parse(p.RawArguments);
        var body = Body(p, args, language);
        string? rawArguments = NonBlank(p.RawArguments);
        object? codeArgument = null;
        bool? number = p.Kind switch
        {
            "SHELL_EXECUTE" => false,
            "FILE_WRITE" or "MEMORY_CREATE" or "SKILL_CREATE" => true,
            "MEMORY_EDIT" or "SKILL_EDIT" when Option(args, "operation") == "replace" => true,
            "MEMORY_UPDATE_ACTIVE" => Option(args, "mode") switch
            {
                "append" or "prepend" => false, "replace" or null => true, _ => null
            },
            _ => null
        };
        var key = p.Kind == "SHELL_EXECUTE" ? "command" : "content";
        if (number.HasValue && Text(args, key) is { } code)
        {
            codeArgument = new { name = key, text = code, rows = number.Value ? Numbered(code) : null };
            rawArguments = Without(args, key);
        }
        else if (rawArguments == "{}" || body is EditBody) rawArguments = null;

        List<string> supplemental = p is { Kind: "MCP", State: "FAILED" }
            ? McpValues(p).Where(v => v != p.ErrorMessage).ToList()
            : [];
        return new(p.Kind, body, rawArguments, codeArgument, supplemental, device, NonBlank(p.Provider));
    }

    private static JsonElement? Document(string? value, string lang) =>
        value == null ? null : ToolDocuments.Project(value, lang);

    private static object Body(Presentation p, JsonElement args, string lang)
    {
        if (p.Kind is "SHELL_EXECUTE" or "SHELL_JOB_GET" or "SHELL_JOB_WAIT" or "SHELL_JOB_STOP")
            return Shell(p, args, lang);

        string Summary() => ToolLabels.Summary(p, lang);
        switch (p.State)
        {
            case "CALLING":
            case "RUNNING":
            case "BACKGROUND_RUNNING":
                return new
                {
                    type = "active", text = Summary(),
                    output = p.LiveOutput ?? (p.State == "CALLING" ? null : Text(p.Result, "output"))
                };
            case "FAILED":
                var claim = p.Name == "phone_claim" ? Text(p.Result, "error") switch
                {
                    "claim_denied" => ToolStrings.Get(lang, "phone_claim_denied"),
                    "claim_timeout" => ToolStrings.Get(lang, "tool_state_timeout"),
                    _ => null
                } : null;
                var reason = claim ?? RemoteCards.Failure(p, lang, true) ?? ToolLabels.SearxngFailure(p, lang) ?? p.ErrorMessage ??
                    (p.Kind == "FILE_TRANSFER" ? Summary() : ToolStrings.Get(lang, "tool_call_failed"));
                return new { type = "failed", text = reason, output = p.LiveOutput };
            case "TIMED_OUT":
                return new { type = "failed", text = Summary(), output = p.LiveOutput };
            case "STOPPED":
                return new { type = "stopped", text = ToolStrings.Get(lang, "tool_execution_stopped") };
        }

        switch (p.Kind)
        {
            case "FILE_GLOB":
                var paths = ArrayItems(Field(p.Result, "files")).Select(v =>
                    SplitPath(v.ToString(), Text(args, "path"))).ToArray();
                return paths.Length == 0 ? Muted(ToolStrings.Get(lang, "tool_found_no_files")) :
                    new { type = "paths", values = paths };
            case "FILE_GREP":
                if (p.Result.ValueKind != JsonValueKind.Object && NonBlank(p.RawResult) is { } clipped)
                    return Documents([clipped], lang);
                var groups = Grep(Field(p.Result, "matches"), args, lang);
                return groups.Length == 0 ? Muted(ToolStrings.Get(lang, "tool_found_no_matches")) :
                    new { type = "grep", groups };
            case "FILE_READ":
                return FileRead(p, lang);
            case "MEMORY_READ":
            case "SKILL_READ":
                if ((p.RawTextResult ?? p.RawResult) is { } markdown)
                {
                    var name = p.Name == "active_memory_read" ? null : p.Subject;
                    var lines = name != null || p.Name == "active_memory_read" ? Numbered(markdown) : null;
                    return FileBody(name, lines is { Length: > 0 } ? lines.Length : null, markdown, lines, null, lang, true);
                }
                break;
            case "FILE_EDIT":
            case "MEMORY_EDIT":
            case "SKILL_EDIT":
            case "MEMORY_UPDATE_ACTIVE":
                if (Edit(p, args, lang) is { } edit) return edit;
                break;
            case "WEB_SEARCH":
                return Search(p, lang);
            case "UNKNOWN" when p.Name == "code_execution" && Field(p.Result, "result") is { ValueKind: JsonValueKind.Object } executed:
                return Documents([JsonSerializer.Serialize(new
                {
                    type = "code_execution", outcome = Text(executed, "outcome"), output = Text(executed, "output")
                })], lang);
            case "MCP":
                var values = McpValues(p);
                if (values.Length != 0) return Documents(values, lang);
                break;
        }
        var raw = NonBlank(p.RawStructuredResult) ?? p.RawResult;
        return string.IsNullOrEmpty(raw) ? Muted(Summary()) : Documents([raw], lang);
    }

    private static string[] McpValues(Presentation p)
    {
        var parts = new[] { p.RawTextResult, p.RawStructuredResult }.Where(s => !string.IsNullOrWhiteSpace(s))
            .Cast<string>().ToArray();
        return parts.Length == 0 && NonBlank(p.RawResult) is { } raw ? [raw] : parts;
    }

    private static object Muted(string text) => new { type = "muted", text };
    private static object Documents(string[] parts, string lang) =>
        new { type = "documents", values = parts.Select(text => ToolDocuments.Project(text, lang)) };

    private static object Shell(Presentation p, JsonElement args, string lang)
    {
        var result = p.Result;
        var nested = Field(result, "result");
        var job = nested.ValueKind == JsonValueKind.Object ? nested : result;
        var fields = new Dictionary<string, string>();
        foreach (var key in new[] { "job_id", "description" })
        {
            var value = Text(job, key) ?? Text(result, key);
            if (!string.IsNullOrWhiteSpace(value) && value != Text(args, key)) fields[key] = value;
        }

        var output = NonBlank(Text(job, "output")) ?? NonBlank(string.Join('\n',
            new[] { Text(job, "stdout"), Text(job, "stderr") }.Where(v => !string.IsNullOrWhiteSpace(v))));
        if (output == null && NonBlank(p.LiveOutput) is { } live && live != "Starting durable background job" &&
            !live.StartsWith("Connecting to ", StringComparison.Ordinal)) output = live;
        if (output == null && p.State != "FAILED") output = ToolStrings.Get(lang, "tool_no_output");
        return new
        {
            type = "shell", status = ToolLabels.ShellExecutionSummary(p, lang),
            device = NonBlank(p.Device) ?? ToolStrings.Get(lang, "tool_unknown_device"),
            error = p.State == "FAILED" ? NonBlank(p.ErrorMessage) : null,
            output, metadata = Document(fields.Count == 0 ? null : JsonSerializer.Serialize(fields), lang)
        };
    }

    private static object Search(Presentation p, string lang)
    {
        var entries = Field(p.Result, "results");
        if (entries.ValueKind != JsonValueKind.Array) entries = Field(Field(p.Result, "action"), "sources");
        if (entries.ValueKind != JsonValueKind.Array) entries = Field(Field(p.Result, "grounding"), "groundingChunks");
        var results = ArrayItems(entries).Select((value, i) =>
        {
            var item = Field(value, "web") is { ValueKind: JsonValueKind.Object } web ? web : value;
            var url = Text(item, "url") ?? Text(item, "href") ?? Text(item, "uri");
            return new
            {
                title = Text(item, "title") ?? ToolStrings.Get(lang, "tool_web_result", i + 1),
                url, safeUrl = CitationPolicy.SafeHttpUrl(url),
                snippet = Text(item, "snippet") ?? Text(item, "description") ?? Text(item, "content") ?? Text(item, "body")
            };
        }).ToArray();
        return results.Length == 0 ? Muted(ToolLabels.Summary(p, lang)) : new { type = "search", results };
    }

    private sealed record CodeRow(int? Number, string Text, bool Context, int[][] Highlights, bool Gap = false);
    private sealed record MatchGroup(FilePath Path, List<CodeRow> Rows);
    private sealed record Hit(int? Number, string Text, bool Matched);
    private static CodeRow[] Numbered(string text)
    {
        if (text.Length == 0) return [];
        if (text.EndsWith('\n')) text = text[..^1];
        return text.Split('\n').Select((line, i) =>
            new CodeRow(i + 1, line.EndsWith('\r') ? line[..^1] : line, false, [])).ToArray();
    }

    private static CodeRow[]? ParseLines(string text)
    {
        if (text.Length == 0) return [];
        var rows = new List<CodeRow>();
        foreach (var line in text.Split('\n'))
        {
            int tab = line.IndexOf('\t');
            if (tab <= 0 || !int.TryParse(line.AsSpan(0, tab), out int number)) return null;
            rows.Add(new(number, line[(tab + 1)..], false, []));
        }
        return rows.ToArray();
    }

    private static object FileRead(Presentation p, string lang)
    {
        var result = p.Result;
        var path = Text(result, "path") ?? p.Subject;
        var content = Text(result, "content") ?? "";
        bool lineMode = Field(result, "start_line").ValueKind != JsonValueKind.Undefined;
        long? Long(string name) => long.TryParse(Field(result, name).ToString(), out var n) ? n : null;
        string? hint = null;
        if (Flag(result, "truncated"))
        {
            hint = lineMode && Long("next_start_line") is { } nextLine
                ? ToolStrings.Get(lang, "tool_read_file_truncated_line", nextLine)
                : ToolStrings.Get(lang, "tool_read_file_truncated", Long("next_offset") ??
                    (Long("offset") ?? 0) + (Long("returned_bytes") ?? Encoding.UTF8.GetByteCount(content)));
        }
        return FileBody(path, Integer(result, "lines"), content, lineMode ? ParseLines(content) : null, hint, lang, false);
    }

    private static object FileBody(string? path, int? count, string content, CodeRow[]? lines, string? hint, string lang, bool stored) =>
        new
        {
            type = "file", path = path == null ? null : SplitPath(path),
            lineCount = count is { } n ? ToolStrings.Get(lang, "tool_line_count", n) : null,
            content, lines, truncationText = hint,
            emptyText = stored || path == null ? ToolStrings.Get(lang, "tool_read_file_empty_default")
                : ToolStrings.Get(lang, "tool_read_file_empty", path)
        };

    private static MatchGroup[] Grep(JsonElement matches, JsonElement args, string lang)
    {
        var byPath = new Dictionary<string, List<Hit>>(StringComparer.Ordinal);
        bool hasContext = false;
        foreach (var match in ArrayItems(matches))
        {
            if (match.ValueKind != JsonValueKind.Object) continue;
            var path = Text(match, "path") ?? "";
            if (!byPath.TryGetValue(path, out var hits)) byPath.Add(path, hits = []);
            int? n = Integer(match, "line");
            string content = Text(match, "content") ?? "";
            if (n == null)
            {
                hits.Add(new(null, content, true));
                continue;
            }
            var before = ArrayItems(Field(match, "before")).ToArray();
            var after = ArrayItems(Field(match, "after")).ToArray();
            hasContext |= before.Length + after.Length != 0;
            for (int i = 0; i < before.Length; i++) hits.Add(new(n - before.Length + i, before[i].ToString(), false));
            hits.Add(new(n, content, true));
            for (int i = 0; i < after.Length; i++) hits.Add(new(n + 1 + i, after[i].ToString(), false));
        }

        var highlight = Highlighter(args);
        var groups = new List<MatchGroup>();
        foreach (var (path, hits) in byPath)
        {
            var numbered = new SortedDictionary<int, Hit>();
            foreach (var hit in hits)
                if (hit.Number is { } key && (!numbered.TryGetValue(key, out var prior) || hit.Matched && !prior.Matched))
                    numbered[key] = hit;
            var ordered = numbered.Values.Concat(hits.Where(h => h.Number == null)).ToList();
            var indent = CommonIndent(ordered);
            int? previous = null;
            var rows = new List<CodeRow>();
            foreach (var hit in ordered)
            {
                if (hasContext && previous != null && hit.Number > (long)previous + 1)
                    rows.Add(new(null, "", false, [], true));
                var text = hit.Text.StartsWith(indent, StringComparison.Ordinal) ? hit.Text[indent.Length..] : hit.Text;
                var ranges = new List<int[]>();
                if (hit.Matched && highlight != null)
                {
                    try
                    {
                        // Browser and desktop both consume half-open UTF-16 offsets.
                        foreach (var span in highlight.EnumerateMatches(text))
                        {
                            if (span.Length != 0) ranges.Add([span.Index, span.Index + span.Length]);
                            if (ranges.Count == 50) break;
                        }
                    }
                    catch (RegexMatchTimeoutException) { highlight = null; ranges.Clear(); }
                }
                rows.Add(new(hit.Number, text, !hit.Matched, ranges.ToArray()));
                previous = hit.Number ?? previous;
            }
            var displayPath = string.IsNullOrWhiteSpace(path)
                ? new FilePath(ToolStrings.Get(lang, "file_path_unknown"), null)
                : SplitPath(path, Text(args, "path"));
            groups.Add(new(displayPath, rows));
        }
        return groups.ToArray();
    }

    private static Regex? Highlighter(JsonElement args)
    {
        if (Text(args, "pattern") is not { Length: > 0 and <= 8192 } pattern) return null;
        var options = RegexOptions.CultureInvariant;
        if (Flag(args, "case_insensitive")) options |= RegexOptions.IgnoreCase;
        try { return new Regex(pattern, options, TimeSpan.FromMilliseconds(50)); }
        catch (ArgumentException) { return null; }
    }

    private static string CommonIndent(IEnumerable<Hit> hits)
    {
        string? prefix = null;
        foreach (var hit in hits)
        {
            if (string.IsNullOrWhiteSpace(hit.Text)) continue;
            int i = 0;
            while (i < hit.Text.Length && hit.Text[i] is ' ' or '\t' &&
                (prefix == null || i < prefix.Length && hit.Text[i] == prefix[i])) i++;
            if (i == 0) return "";
            prefix = hit.Text[..i];
        }
        return prefix ?? "";
    }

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
