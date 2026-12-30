using Target = Agora.Execution.ShellDeviceCatalog.Target;
using System.Text.Json;

namespace Agora.Execution;

// Resolve from the offered snapshot, authorize against live settings and
// device identities before each effect. Display media never gains local access.
internal sealed class ShellToolAccess(ShellDeviceCatalog catalog, Func<bool> localEnabled, Func<string, bool> enabled)
{
    internal bool Enabled(string conversation) => enabled(conversation);
    internal Target[] Targets() => catalog.Targets(localEnabled());

    internal void CheckShellTarget(string id, Target target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enabled(id) || !Targets().Contains(target))
            throw new ArgumentException("Shell access is disabled or the selected device changed.");
    }

    internal static Target SelectTarget(Target[] targets, string? name, bool standard)
    {
        var matches = targets.Where(t => (!standard || t.Ssh is null) &&
            (string.IsNullOrWhiteSpace(name) || t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException("Unknown, unavailable or ambiguous server. Use shell_list.");
    }

    // The normal tool reader also accepts local paths. Markdown may only read a
    // named, enabled Conch target after the conversation's shell gate succeeds.
    internal async Task<byte[]> ReadConchPictureAsync(string id, string server, string path, CancellationToken token)
    {
        var target = SelectTarget(Targets(), server, true);
        if (target.Client is null) throw new InvalidDataException();
        CheckShellTarget(id, target, token);
        var bytes = await LoadShellImageAsync(target, path, token).ConfigureAwait(false);
        CheckShellTarget(id, target, token);
        return bytes;
    }
    internal Task<byte[]> ReadImageSourceAsync(string conversationId, string server, string path, CancellationToken token)
    {
        var target = SelectTarget(Targets(), server, true);
        CheckShellTarget(conversationId, target, token);
        return LoadShellImageAsync(target, path, token);
    }

    internal static async Task<byte[]> LoadShellImageAsync(Target target, string path, CancellationToken token)
    {
        const int max = 20 * 1024 * 1024;
        byte[] bytes;
        if (target.Client is { } client)
        {
            var image = await client.PostAsync("/file/image", new(JsonSerializer.Serialize(new { path })), token).ConfigureAwait(false);
            string data = image.Element.GetProperty("data").GetString() ?? "";
            if (data.Length > (max + 2) / 3 * 4) throw new InvalidDataException("Image exceeds 20 MiB.");
            bytes = Convert.FromBase64String(data);
        }
        else
        {
            await using var input = File.OpenRead(ShellFiles.LocalPath(path));
            if (input.Length > max) throw new InvalidDataException("Image exceeds 20 MiB.");
            bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        }
        if (bytes.Length > max) throw new InvalidDataException("Image exceeds 20 MiB.");
        ShellImages.Mime(bytes);
        return bytes;
    }

}

internal static class ShellImages
{
    public static string Mime(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        throw new InvalidDataException("Unsupported image format.");
    }
}
