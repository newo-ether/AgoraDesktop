using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Renci.SshNet;

namespace Agora.Execution;

// The same bounded text operations serve local disks and SFTP. Conch owns remote edits and searches.
internal sealed class ShellFiles(SftpClient? sftp = null)
{
    internal const int MiB = 1048576;
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly SemaphoreSlim[] WriteLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static string Required(JsonNode obj, string key) =>
        obj[key]?.GetValue<string>() ?? throw new ArgumentException($"{key} is required.");

    private static IEnumerable<JsonNode> Edits(JsonObject args)
    {
        if (!args.ContainsKey("edits")) return [args];
        if (args["edits"] is not JsonArray { Count: > 0 and <= 100 } edits || edits.Any(v => v is not JsonObject))
            throw new ArgumentException("Provide 1 to 100 edits.");
        return edits.OfType<JsonObject>();
    }

    internal static void Validate(string name, JsonObject args)
    {
        if (name is "file_glob" or "file_grep")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(Required(args, "pattern"));
            if (args["depth"]?.GetValue<int>() < 0) throw new ArgumentException("Depth cannot be negative.");
            if (name == "file_grep") args["context"] = Math.Clamp(args["context"]?.GetValue<int>() ?? 0, 0, 10);
            return;
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(Required(args, "path"));
        if (args["expected_sha256"]?.GetValue<string>() is { Length: > 0 } expected &&
            (expected.Length != 64 || !expected.All(Uri.IsHexDigit))) throw new ArgumentException("Invalid expected_sha256.");
        if (name == "file_write" && Strict.GetByteCount(Required(args, "content")) > MiB)
            throw new ArgumentException("Content exceeds 1 MiB.");
        if (name is "file_edit" or "file_multi_edit")
        {
            if (args.ContainsKey("edits") != (name == "file_multi_edit")) throw new ArgumentException("Wrong edit format.");
            long bytes = 0;
            foreach (var edit in Edits(args))
            {
                string old = Required(edit, "old_string"), replacement = Required(edit, "new_string");
                if (old.Length == 0) throw new ArgumentException("old_string cannot be empty.");
                bytes += Strict.GetByteCount(old) + Strict.GetByteCount(replacement);
                if (bytes > MiB) throw new ArgumentException("Edits exceed 1 MiB.");
                _ = edit["replace_all"]?.GetValue<bool>();
            }
        }
    }

    internal static string Preview(JsonObject args)
    {
        var text = new StringBuilder("Edit ").AppendLine(Required(args, "path"));
        foreach (var edit in Edits(args))
        {
            text.AppendLine(edit["replace_all"]?.GetValue<bool>() == true ? "@@ replace all @@" : "@@ replace once @@");
            text.Append("- ").AppendLine(Required(edit, "old_string").Replace("\n", "\n- "));
            text.Append("+ ").AppendLine(Required(edit, "new_string").Replace("\n", "\n+ "));
        }
        return text.ToString();
    }

    internal static string LocalPath(string path)
    {
        if (!ExecutionPlatform.Current.IsLocalDiskPath(path))
            throw new ArgumentException("Choose an absolute local disk path.");
        return Path.GetFullPath(path);
    }

    private string Resolve(string? path)
    {
        if (sftp is null) return LocalPath(string.IsNullOrEmpty(path)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : path);
        if (string.IsNullOrEmpty(path)) return sftp.WorkingDirectory;
        if (!path.StartsWith('/')) throw new ArgumentException("Use an absolute SFTP path.");
        return path;
    }

    private Stream Open(string path) => sftp is null ? File.OpenRead(path) : sftp.OpenRead(path);
    private bool Exists(string path) => sftp is null ? File.Exists(path) : sftp.Exists(path);
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static AgentToolResult Result(object value) => new(JsonSerializer.Serialize(value));

    internal AgentToolResult Execute(string tool, JsonObject data, CancellationToken token)
    {
        string path = Resolve(data["path"]?.GetValue<string>());
        token.ThrowIfCancellationRequested();
        if (tool is "file_glob" or "file_grep") return Search(tool, path, data, token);
        if (tool == "file_read")
        {
            using var input = Open(path);
            return Read(input, data, token);
        }
        var gate = WriteLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) % WriteLocks.Length];
        gate.Wait(token);
        try { return Change(tool, path, data, token); }
        finally { gate.Release(); }
    }

    private AgentToolResult Change(string name, string path, JsonObject data, CancellationToken token)
    {
        string? expected = data["expected_sha256"]?.GetValue<string>();
        bool edit = name != "file_write";
        bool present = Exists(path);
        if (present && (sftp is null ? File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) :
                !sftp.Get(path).IsRegularFile || sftp.Get(path).IsSymbolicLink))
            throw new IOException("Expected a regular file.");
        byte[]? prior = null;
        if (edit || !string.IsNullOrEmpty(expected))
        {
            using var stream = Open(path);
            if (stream.Length > 16 * MiB) throw new IOException("File exceeds 16 MiB.");
            prior = new byte[stream.Length];
            stream.ReadExactly(prior);
            if (!string.IsNullOrEmpty(expected) && !expected.Equals(Hash(prior), StringComparison.OrdinalIgnoreCase))
                throw new IOException("SHA-256 mismatch. Read the latest file before editing.");
        }
        var replacements = 0;
        var snippets = new List<object>();
        string text;
        if (!edit) text = Required(data, "content");
        else
        {
            text = Strict.GetString(prior!);
            foreach (var operation in Edits(data))
            {
                token.ThrowIfCancellationRequested();
                text = Replace(text, operation, ref replacements, snippets);
            }
        }
        var bytes = Strict.GetBytes(text);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool staged = false;
        try
        {
            using (Stream output = sftp is null ? ExecutionPlatform.Current.CreateStage(stage) :
                sftp.Open(stage, FileMode.CreateNew, FileAccess.Write))
            {
                staged = true;
                output.Write(bytes);
                if (output is FileStream disk) disk.Flush(true);
            }
            if (prior is not null)
            {
                using var check = Open(path);
                if (check.Length != prior.Length || !SHA256.HashData(check).AsSpan().SequenceEqual(SHA256.HashData(prior)))
                    throw new IOException("File changed during editing.");
            }
            token.ThrowIfCancellationRequested();
            if (sftp is null)
            {
                ExecutionPlatform.Current.CommitFile(stage, path, present);
            }
            else
            {
                if (present)
                {
                    var mode = sftp.GetAttributes(path);
                    int Bits(bool r, bool w, bool x) => (r ? 4 : 0) + (w ? 2 : 0) + (x ? 1 : 0);
                    sftp.ChangePermissions(stage, (short)(100 * Bits(mode.OwnerCanRead, mode.OwnerCanWrite, mode.OwnerCanExecute)
                        + 10 * Bits(mode.GroupCanRead, mode.GroupCanWrite, mode.GroupCanExecute)
                        + Bits(mode.OthersCanRead, mode.OthersCanWrite, mode.OthersCanExecute)));
                }
                sftp.RenameFile(stage, path, present);
            }
            staged = false;
        }
        finally
        {
            if (staged)
                try { if (sftp is null) File.Delete(stage); else sftp.DeleteFile(stage); }
                catch (Exception) { /* Keep the original failure. */ }
        }
        return Result(new { type = name, path, ok = true, sha256 = Hash(bytes), replacements, snippets, snippets_truncated = replacements > snippets.Count });
    }

    private static string Replace(string text, JsonNode edit, ref int count, List<object> snippets)
    {
        string old = Required(edit, "old_string").Replace("\r\n", "\n");
        string replacement = Required(edit, "new_string").Replace("\r\n", "\n");
        bool all = edit["replace_all"]?.GetValue<bool>() == true;
        string normalized = text.Replace("\r\n", "\n");
        int pos = normalized.IndexOf(old, StringComparison.Ordinal);
        if (pos < 0) throw new IOException("old_string was not found.");
        if (!all && normalized.IndexOf(old, pos + old.Length, StringComparison.Ordinal) >= 0)
            throw new IOException("Multiple matches. Include more context or pass replace_all.");
        var result = new StringBuilder();
        string ending = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        int consumed = 0, original = 0;
        void Advance(int until, bool copy)
        {
            int start = original;
            while (consumed < until)
            {
                if (text[original] == '\r' && original + 1 < text.Length && text[original + 1] == '\n') original++;
                original++; consumed++;
            }
            if (copy) result.Append(text, start, original - start);
        }
        string crlfReplacement = replacement.Replace("\n", "\r\n");
        while (pos >= 0)
        {
            Advance(pos, true);
            int start = original;
            Advance(pos + old.Length, false);
            var match = text.AsSpan(start, original - start);
            bool crlf = match.Contains('\n') ? match.Contains("\r\n", StringComparison.Ordinal) : ending.Length == 2;
            if (snippets.Count < 5)
                snippets.Add(new { start_line = 1 + normalized.AsSpan(0, pos).Count('\n'), lines = Prefix(replacement, 1000).Split('\n').Take(8) });
            result.Append(crlf ? crlfReplacement : replacement);
            if (result.Length > 16 * MiB) throw new IOException("Edit exceeds 16 MiB.");
            count++;
            pos = all ? normalized.IndexOf(old, consumed, StringComparison.Ordinal) : -1;
        }
        result.Append(text, original, text.Length - original);
        string value = result.ToString();
        if (Strict.GetByteCount(value) > 16 * MiB) throw new IOException("Edit exceeds 16 MiB.");
        return value;
    }

    private static string Prefix(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private static (long Offset, int Limit, int Start, int Count) Page(JsonObject data)
    {
        int start = data["start_line"]?.GetValue<int>() ?? 0;
        int count = data["max_lines"]?.GetValue<int>() ?? 0;
        if (start < 0 || count < 0) throw new ArgumentException("Line numbers must be positive.");
        int limit = data["limit"]?.GetValue<int>() ?? 0;
        return (Math.Max(0, data["offset"]?.GetValue<long>() ?? 0), limit is > 0 and <= MiB ? limit : MiB,
            start == 0 && count > 0 ? 1 : start, count == 0 ? 200 : Math.Min(count, 5000));
    }

    private static AgentToolResult Read(Stream input, JsonObject data, CancellationToken token)
    {
        long size = input.Length;
        var (offset, limit, start, count) = Page(data);
        offset = Math.Min(size, offset);
        string? hash = null;
        int total = 0;
        if (size <= 16 * MiB)
        {
            var full = new byte[size];
            input.ReadExactly(full);
            hash = Hash(full);
            total = full.AsSpan().Count((byte)10) + (full.Length > 0 && full[^1] != 10 ? 1 : 0);
        }
        token.ThrowIfCancellationRequested();
        input.Position = offset;
        var bytes = new byte[Math.Min(size - offset, start == 0 ? limit : 16 * MiB)];
        input.ReadExactly(bytes);
        return FormatRead(data, offset, bytes, size, start, count, limit, total, hash);
    }

    private static AgentToolResult FormatRead(JsonObject data, long offset, byte[] bytes, long size, int start,
        int count, int limit, int total, string? hash, long? consumed = null)
    {
        string path = Required(data, "path");
        int skip = 0;
        while (skip < Math.Min(3, bytes.Length) && (bytes[skip] & 0xc0) == 0x80) skip++;
        int end = bytes.Length;
        if (size > offset + end && consumed is null)
        {
            int last = end - 1;
            while (last > skip && (bytes[last] & 0xc0) == 0x80) last--;
            if (last > skip && Rune.DecodeFromUtf8(bytes.AsSpan(last), out _, out _) == System.Buffers.OperationStatus.NeedMoreData)
                end = last;
        }
        // Keep the structured envelope parseable at Android's 100k result limit.
        int capacity = Math.Max(0, 99000 - JsonEncodedText.Encode(path).EncodedUtf8Bytes.Length);
        if (start == 0)
        {
            string value = Encoding.UTF8.GetString(bytes, skip, end - skip);
            if (JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length > capacity)
            {
                int low = 0, high = Math.Min(value.Length, capacity);
                while (low < high)
                {
                    int middle = low + (high - low + 1) / 2;
                    int boundary = middle > 0 && char.IsHighSurrogate(value[middle - 1]) ? middle - 1 : middle;
                    if (JsonEncodedText.Encode(value.AsSpan(0, boundary)).EncodedUtf8Bytes.Length > capacity) high = middle - 1;
                    else low = middle;
                }
                if (low > 0 && char.IsHighSurrogate(value[low - 1])) low--;
                if (low == 0) throw new IOException("File path leaves no room for a result.");
                value = value[..low];
                consumed = end = skip + Encoding.UTF8.GetByteCount(value);
            }
            long nextOffset = offset + (consumed ?? end);
            return Result(new { type = "file_read", path, content = value, offset, limit, total_bytes = size, total_lines = total,
                returned_bytes = end - skip, sha256 = hash, lines = value.AsSpan().Count('\n') + (value.Length > 0 && value[^1] != '\n' ? 1 : 0),
                truncated = nextOffset < size, next_offset = nextOffset });
        }
        int line = 1, i = skip;
        var text = new StringBuilder();
        int selected = 0;
        bool clipped = false;
        while (i < end && selected < count)
        {
            int lf = Array.IndexOf(bytes, (byte)10, i, end - i);
            if (lf < 0 && offset + end < size) break;
            int len = (lf < 0 ? end : lf) - i;
            if (line >= start)
            {
                string value = Encoding.UTF8.GetString(bytes, i, Math.Min(len, 64000)).TrimEnd('\r');
                if (value.Length > 16000) { value = Prefix(value, 16000); clipped = true; }
                int cost = JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 16;
                if (cost > capacity) break;
                capacity -= cost;
                if (selected > 0) text.Append('\n');
                text.Append(line.ToString().PadLeft(6)).Append('\t').Append(value);
                selected++;
            }
            i = lf < 0 ? end : lf + 1;
            line++;
        }
        if (selected == 0 && i < end && offset + end < size) i = end;
        if (selected == 0 && i == skip && i < end) throw new IOException("File path leaves no room for a line.");
        return Result(new { type = "file_read", path, content = text.ToString(), offset, start_line = start, end_line = start + selected - 1,
            lines = selected, total_lines = total, total_bytes = size, sha256 = hash, has_more = offset + i < size, truncated = offset + i < size,
            next_start_line = start + selected, next_offset = offset + i, long_lines_clipped_at_chars = clipped ? 16000 : 0 });
    }

    internal static async Task<AgentToolResult> ConchAsync(ConchClient client, string tool, JsonObject data, CancellationToken token)
    {
        if (tool == "file_read")
        {
            var (offset, limit, start, count) = Page(data);
            string path = Required(data, "path");
            using var collected = new MemoryStream();
            int lines = 0, total = 0;
            long size = 0, position = offset;
            string? hash = null;
            for (int pages = 0; pages < 16; pages++)
            {
                var payload = JsonSerializer.Serialize(new { path, offset = position, limit = start == 0 ? limit : MiB });
                var response = await client.PostAsync("/file/read", new(payload), token).ConfigureAwait(false);
                var obj = JsonNode.Parse(response.Json)!.AsObject();
                if (obj["error"] is not null) return new(response.Json, true);
                if (obj["content"]?.GetValue<string>() is not { } content) return new(response.Json);
                long read = obj["bytesRead"]?.GetValue<long>() ?? Encoding.UTF8.GetByteCount(content);
                if (read is < 0 or > MiB || Encoding.UTF8.GetByteCount(content) > 3 * MiB)
                    throw new IOException("Invalid Conch read length.");
                if (pages == 0)
                {
                    size = obj["size"]?.GetValue<long>() ?? checked(position + read);
                    total = obj["totalLines"]?.GetValue<int>() ?? 0;
                    hash = obj["sha256"]?.GetValue<string>();
                }
                else if (hash is not null && hash != obj["sha256"]?.GetValue<string>())
                    throw new IOException("Remote file changed during paging.");
                collected.Write(Encoding.UTF8.GetBytes(content));
                position = checked(position + read);
                lines += content.AsSpan().Count('\n');
                if (start == 0 || lines >= (long)start + count || read == 0 || position >= size) break;
            }
            return FormatRead(data, Math.Min(size, offset), collected.ToArray(), size, start, count, limit, total, hash, position - offset);
        }
        if (tool == "file_grep")
        {
            if (data["case_insensitive"]?.GetValue<bool>() == true) data["pattern"] = "(?i)" + Required(data, "pattern");
            data.Remove("case_insensitive");
        }
        if (tool == "file_multi_edit" && data["edits"]!.AsArray().Count == 1)
        {
            var edit = data["edits"]![0]!;
            foreach (string key in new[] { "old_string", "new_string", "replace_all" })
                data[key] = edit[key]?.DeepClone();
            data.Remove("edits");
        }
        string route = tool == "file_multi_edit" ? "edit" : tool[5..];
        var result = await client.PostAsync("/file/" + route, new(data.ToJsonString()), token).ConfigureAwait(false);
        return new(result.Json, result.Element.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String);
    }

    private IEnumerable<string> Files(string root, int maxDepth, CancellationToken token)
    {
        if (Exists(root) && (sftp is null || sftp.Get(root).IsRegularFile)) { yield return root; yield break; }
        var pending = new Stack<(string Path, int Level)>();
        pending.Push((root, 1));
        while (pending.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            var entries = sftp is null
                ? Directory.EnumerateFileSystemEntries(dir.Path, "*", new EnumerationOptions {
                    AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                    .Select(path => (Path: path, Name: Path.GetFileName(path), Directory: Directory.Exists(path)))
                : sftp.ListDirectory(dir.Path).Where(entry => !entry.IsSymbolicLink && (entry.IsDirectory || entry.IsRegularFile))
                    .Select(entry => (Path: entry.FullName, entry.Name, Directory: entry.IsDirectory));
            foreach (var file in entries)
            {
                token.ThrowIfCancellationRequested();
                if (file.Name is "." or ".." or ".git" or ".hg" or ".svn") continue;
                if (!file.Directory) yield return file.Path;
                else if (maxDepth == 0 || dir.Level < maxDepth) pending.Push((file.Path, dir.Level + 1));
            }
        }
    }

    private AgentToolResult Search(string tool, string root, JsonObject data, CancellationToken token)
    {
        bool grep = tool == "file_grep";
        string pattern = Required(data, "pattern");
        string filter = grep ? data["glob"]?.GetValue<string>() ?? "" : pattern;
        var glob = new Regex("^" + Regex.Escape(filter.Replace('\\', '/')).Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$",
            RegexOptions.CultureInvariant | (sftp is null ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromMilliseconds(150));
        var regex = grep ? new Regex(pattern, RegexOptions.CultureInvariant |
            (data["case_insensitive"]?.GetValue<bool>() == true ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromMilliseconds(150)) : null;
        int context = data["context"]?.GetValue<int>() ?? 0, large = 0;
        var files = new List<string>();
        var matches = new List<object>();
        bool truncated = false;
        foreach (string path in Files(root, data["depth"]?.GetValue<int>() ?? 0, token))
        {
            string relative = path == root ? Path.GetFileName(path) : path[root.Length..].Replace('\\', '/').TrimStart('/');
            if (filter.Length > 0 && !glob.IsMatch(filter.IndexOfAny(['/', '\\']) >= 0 ? relative : Path.GetFileName(path))) continue;
            if (!grep)
            {
                if (files.Count == 1000) { truncated = true; break; }
                files.Add(path);
                continue;
            }
            using var input = Open(path);
            if (input.Length > 500 * 1024) { large++; continue; }
            byte[] bytes = new byte[input.Length];
            input.ReadExactly(bytes);
            if (bytes.Contains((byte)0)) continue;
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            int count = lines.Length - (lines[^1].Length == 0 ? 1 : 0);
            static string Clip(string value)
            {
                string line = value.TrimEnd('\r');
                return Prefix(line, 500);
            }
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!regex!.IsMatch(lines[i].TrimEnd('\r'))) continue;
                if (matches.Count == 500) { truncated = true; break; }
                matches.Add(new { path, line = i + 1, content = Clip(lines[i]),
                    before = lines[Math.Max(0, i - context)..i].Select(Clip),
                    after = lines[(i + 1)..Math.Min(count, i + 1 + context)].Select(Clip) });
            }
            if (truncated) break;
        }
        return grep ? Result(new { type = tool, matches, truncated, skipped_large_files = large }) : Result(new { type = tool, files, truncated });
    }
}
