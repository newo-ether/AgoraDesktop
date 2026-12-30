using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// The private pipe carries only committed upload IDs. The installed client
// derives its own worker directory and never accepts a caller-provided path.
internal sealed class FiloUploads : IDisposable
{
    private readonly List<(string Name, FileStream Content)> files = [];
    internal IReadOnlyList<(string Name, FileStream Content)> Files => files;

    internal static async Task<FiloUploads> OpenAsync(JsonElement command, string? directory, CancellationToken token)
    {
        if (!command.TryGetProperty("uploadIds", out var ids) || ids.ValueKind != JsonValueKind.Array ||
            ids.GetArrayLength() is < 1 or > 16) throw new InvalidDataException();
        var root = directory ?? ExecutionPlatform.Current.FiloUploadsPath;
        var result = new FiloUploads();
        try
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in ids.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 32 } id ||
                    !id.All(char.IsAsciiHexDigitLower) || !seen.Add(id)) throw new InvalidDataException();
                string receipt = Path.Combine(root, id + ".json");
                if (!SqliteConversationStore.IsManagedAttachment(receipt, root)) throw new InvalidDataException();
                using var metadata = File.OpenRead(receipt);
                if (metadata.Length is < 1 or > 4096) throw new InvalidDataException();
                using var document = await JsonDocument.ParseAsync(metadata, cancellationToken: token).ConfigureAwait(false);
                var row = document.RootElement;
                if (row.GetProperty("id").GetString() != id || row.GetProperty("name").GetString() is not { Length: > 0 } name ||
                    name != name.Trim() || Encoding.UTF8.GetByteCount(name) > 240 || name.EndsWith('.') ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                    !row.GetProperty("size").TryGetInt64(out var size) || size is < 0 or > 20 * 1024 * 1024 ||
                    row.GetProperty("sha256").GetString() is not { Length: 64 } digest) throw new InvalidDataException();
                var path = Path.Combine(root, id + "-" + name);
                if (!SqliteConversationStore.IsManagedAttachment(path, root)) throw new InvalidDataException();
                var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                result.files.Add((name, input));
                if (input.Length != size ||
                    !Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)).Equals(digest, StringComparison.Ordinal))
                    throw new InvalidDataException();
                input.Position = 0;
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var file in files) file.Content.Dispose();
        files.Clear();
    }
}
