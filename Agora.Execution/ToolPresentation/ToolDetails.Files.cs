using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

public static partial class ToolDetails
{
    private sealed record FilePath(string Name, string? Directory);
    private sealed record CodeRow(int? Number, string Text, bool Context, int[][] Highlights, bool Gap = false);
    private sealed record MatchGroup(FilePath Path, List<CodeRow> Rows);
    private sealed record Hit(int? Number, string Text, bool Matched);

    // A chat can carry paths from either OS. Do not resolve them on this host.
    private static FilePath SplitPath(string value, string? root = null)
    {
        var trimmed = value.TrimEnd('/', '\\');
        if (trimmed.Length == 0) trimmed = value;
        int slash = trimmed.LastIndexOfAny(['/', '\\']);
        if (slash < 0) return new(trimmed, null);
        var directory = trimmed[..Math.Max(slash, 1)];
        if (directory.Length == 2 && directory[1] == ':') directory += trimmed[slash];
        var name = trimmed[(slash + 1)..];
        var prefix = root?.TrimEnd('/', '\\');
        if (!string.IsNullOrEmpty(prefix) && directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = directory[prefix.Length..];
            if (rest.Length == 0) return new(name, null);
            if (rest[0] is '/' or '\\') directory = rest[1..];
        }
        return new(name, directory);
    }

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
}
