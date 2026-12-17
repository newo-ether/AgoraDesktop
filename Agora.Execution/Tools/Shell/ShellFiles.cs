using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Renci.SshNet;

namespace Agora.Execution;

// The same bounded text operations serve Windows and SFTP. Conch owns remote edits and searches.
internal sealed partial class ShellFiles(SftpClient? sftp = null)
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
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            (OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':')))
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
            using (Stream output = sftp is null ? File.Open(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None) :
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
                if (present && OperatingSystem.IsWindows()) File.Replace(stage, path, null);
                else File.Move(stage, path, present);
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
}
