using static Agora.Execution.ToolDetailValues;
using System.Text.Json;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

internal static class ToolEdits
{
    internal sealed record DiffLine(string Kind, string Text);
    internal sealed record Hunk(int? Index, bool ReplaceAll, List<DiffLine> Lines);
    internal sealed record EditFile(FilePath Path, string OperationLabel, List<Hunk> Hunks, FilePath? MoveTo);
    internal sealed record EditBody(FilePath? Path, string? EditCount, string ReplaceAllLabel, List<Hunk> Hunks,
        string Status, List<EditFile> Files)
    {
        public string Type => "edit";
    }

    internal static EditBody? Edit(Presentation p, JsonElement args, string lang)
    {
        bool file = p.Kind == "FILE_EDIT";
        bool activeMemory = p.Kind == "MEMORY_UPDATE_ACTIVE";
        if (!file && Option(args, activeMemory ? "mode" : "operation") != "patch") return null;
        string? path = file ? Text(p.Result, "path") ?? Text(args, "path")
            : activeMemory ? null : Text(args, "name");
        var edits = file ? Field(args, "edits") : default;
        if (edits.ValueKind == JsonValueKind.String)
        {
            edits = Parse(edits.GetString());
            if (edits.ValueKind != JsonValueKind.Array) return null;
        }
        JsonElement[] replacements;
        if (edits.ValueKind == JsonValueKind.Array)
        {
            if (edits.GetArrayLength() is < 1 or > 100) return null;
            replacements = edits.EnumerateArray().ToArray();
        }
        else if (edits.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) replacements = [args];
        else return null;

        var hunks = new List<Hunk>();
        foreach (var item in replacements)
        {
            if (Text(item, "old_string") is not { Length: > 0 } old) return null;
            var replacement = Text(item, "new_string");
            if (file && replacement == null) return null;
            hunks.Add(Diff(hunks.Count + 1, replacements.Length, old, replacement ?? "", file && Flag(item, "replace_all")));
        }
        return new(path == null ? null : SplitPath(path),
            hunks.Count > 1 ? ToolStrings.Get(lang, "tool_edit_count", hunks.Count) : null,
            ToolStrings.Get(lang, "tool_edit_replace_all"), hunks, ToolLabels.Summary(p, lang), []);
    }

    private static Hunk Diff(int index, int count, string before, string after, bool replaceAll)
    {
        static string[] Rows(string text) => text.Length == 0 ? [] : text.Replace("\r\n", "\n").Split('\n');
        var old = Rows(before);
        var changed = Rows(after);
        int prefix = 0, suffix = 0, common = Math.Min(old.Length, changed.Length);
        while (prefix < common && old[prefix] == changed[prefix]) prefix++;
        while (suffix < common - prefix && old[^(suffix + 1)] == changed[^(suffix + 1)]) suffix++;

        var lines = new List<DiffLine>();
        for (int i = Math.Max(0, prefix - 3); i < prefix; i++) lines.Add(new("context", old[i]));
        for (int i = prefix; i < old.Length - suffix; i++) lines.Add(new("removed", old[i]));
        for (int i = prefix; i < changed.Length - suffix; i++) lines.Add(new("added", changed[i]));
        for (int i = old.Length - suffix; i < Math.Min(old.Length, old.Length - suffix + 3); i++)
            lines.Add(new("context", old[i]));
        return new(count > 1 ? index : null, replaceAll, lines);
    }

    // Consume protocol headers once. Incomplete or unknown sections keep their raw document.
    internal static List<EditFile>? Patch(string? patch, string language)
    {
        if (patch == null) return null;
        var lines = patch.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        if (lines[0] != "*** Begin Patch" || lines[^1] != "*** End Patch") return null;
        var files = new List<EditFile>();
        int i = 1;
        while (i < lines.Length - 1)
        {
            var header = lines[i++];
            var operation = header switch
            {
                _ when header.StartsWith("*** Update File: ", StringComparison.Ordinal) => "update",
                _ when header.StartsWith("*** Add File: ", StringComparison.Ordinal) => "add",
                _ when header.StartsWith("*** Delete File: ", StringComparison.Ordinal) => "delete",
                _ => null
            };
            if (operation == null) return null;
            var path = NonBlank(header[(header.IndexOf(": ", StringComparison.Ordinal) + 2)..]);
            if (path == null) return null;
            string? move = null;
            const string prefix = "*** Move to: ";
            if (lines[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                move = NonBlank(lines[i++][prefix.Length..]);
                if (move == null || operation != "update") return null;
            }
            int start = i;
            while (i < lines.Length - 1 && !lines[i].StartsWith("*** ", StringComparison.Ordinal)) i++;
            var rows = lines[start..i];
            if (lines[i] == "*** End of File")
            {
                if (operation != "update") return null;
                i++;
            }
            if (operation == "add")
            {
                if (rows.Any(row => !row.StartsWith('+'))) return null;
                rows = rows.Select(row => row[1..]).ToArray();
            }
            if (operation == "delete" && rows.Length != 0) return null;
            if (FileDiff(path, move, operation, rows, false, language) is not { } file) return null;
            files.Add(file);
        }
        return files;
    }

    internal static List<EditFile>? Changes(JsonElement changes, string language)
    {
        var files = new List<EditFile>();
        foreach (var change in ArrayItems(changes))
        {
            var kind = Field(change, "kind");
            if (NonBlank(Text(change, "path")) is not { } path || Text(change, "diff") is not { } diff ||
                change.EnumerateObject().Any(e => e.Name is not ("path" or "kind" or "diff" or "move_path")) ||
                kind.ValueKind == JsonValueKind.Object && kind.EnumerateObject().Any(e => e.Name is not ("type" or "move_path")))
                return null;
            var operation = Text(kind, "type") ?? Text(change, "kind");
            if (operation is not ("update" or "add" or "delete")) return null;
            var move = Text(kind, "move_path") ?? Text(change, "move_path");
            if (move != null && (operation != "update" || NonBlank(move) == null ||
                Text(change, "move_path") is { } target && move != target)) return null;
            diff = diff.Replace("\r\n", "\n");
            string[] rows = diff.Length == 0 ? [] : (diff.EndsWith('\n') ? diff[..^1] : diff).Split('\n');
            if (FileDiff(path, move, operation, rows, true, language) is not { } file) return null;
            files.Add(file);
        }
        return files;
    }

    private static EditFile? FileDiff(string path, string? move, string operation, string[] rows, bool unified, string language)
    {
        var hunks = new List<Hunk>();
        if (operation != "update")
        {
            var kind = operation == "add" ? "added" : "removed";
            if (rows.Length > 0) hunks.Add(new(null, false, rows.Select(r => new DiffLine(kind, r)).ToList()));
        }
        else if (rows.Length > 0 || !unified || move == null)
        {
            int i = 0;
            bool Header(string value) => i < rows.Length && rows[i].StartsWith(value, StringComparison.Ordinal);
            if (unified)
            {
                if (Header("diff --git ")) i++;
                if (Header("index ")) i++;
                if (Header("--- "))
                {
                    i++;
                    if (!Header("+++ ")) return null;
                    i++;
                }
            }
            List<DiffLine>? current = null;
            for (; i < rows.Length; i++)
            {
                var row = rows[i];
                if (row == "@@" || Header("@@ "))
                {
                    if (current?.Count == 0) return null;
                    current = [];
                    hunks.Add(new(null, false, current));
                    continue;
                }
                if (current == null) return null;
                if (unified && row == "\\ No newline at end of file" && current.Count > 0) continue;
                string? kind = row.FirstOrDefault() switch { '+' => "added", '-' => "removed", ' ' => "context", _ => null };
                if (kind == null) return null;
                current.Add(new(kind, row[1..]));
            }
            if (current == null || current.Count == 0) return null;
            if (hunks.Count > 1)
                for (int n = 0; n < hunks.Count; n++) hunks[n] = hunks[n] with { Index = n + 1 };
        }
        string label = ToolStrings.Get(language, "tool_edit_operation_" + (move == null ? operation : "move"));
        return new(SplitPath(path), label, hunks, move == null ? null : SplitPath(move));
    }
}
