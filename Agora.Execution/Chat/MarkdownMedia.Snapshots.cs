using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;
using SkiaSharp;

namespace Agora.Execution;

public sealed partial class MarkdownMedia
{
    private const int MaxBytes = 20 * 1024 * 1024;
    private sealed record Receipt(string Extension, string Sha256, int Length);

    private async Task<string?> ResolveAsync(string key, string conversationId, string messageId, Target image,
        StoredMessage[]? branch, CancellationToken lifetimeToken)
    {
        try
        {
            await permits.WaitAsync(lifetimeToken).ConfigureAwait(false);
            try
            {
                string root = Path.Combine(runtime.Paths.Root, "markdown-media");
                Directory.CreateDirectory(root);
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return null;
                string receipt = Path.Combine(root, key + ".json");
                // A receipt is authoritative even when its artifact is lost or corrupt.
                if (File.Exists(receipt)) return Reopen(root, key, receipt);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var token = timeout.Token;
                var bytes = image.Server.Length == 0
                    ? await DownloadAsync(image.Path, token).ConfigureAwait(false)
                    : await DeviceAsync(conversationId, messageId, image, branch, token).ConfigureAwait(false);
                if (bytes is not { Length: > 0 and <= MaxBytes } || RasterExtension(bytes) is not { } extension) return null;
                string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                string file = Path.Combine(root, key + "-" + hash + extension);
                await CommitAsync(file, bytes, token).ConfigureAwait(false);
                var metadata = JsonSerializer.SerializeToUtf8Bytes(new Receipt(extension, hash, bytes.Length));
                await CommitAsync(receipt, metadata, token).ConfigureAwait(false);
                return Reopen(root, key, receipt);
            }
            finally { permits.Release(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or HttpRequestException or TimeoutException or
            OperationCanceledException or FormatException or JsonException or KeyNotFoundException or
            NotSupportedException or OverflowException or CryptographicException)
        {
            // Broken images are display failures only. Never reveal URLs or device details.
            return null;
        }
    }

    private static async Task CommitAsync(string target, byte[] bytes, CancellationToken token)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try { File.Move(temp, target); }
            catch (IOException) when (File.Exists(target)) { /* An earlier read won. */ }
        }
        finally { File.Delete(temp); }
    }

    private static string? Reopen(string root, string key, string receipt)
    {
        if (!SqliteConversationStore.IsManagedAttachment(receipt, root) || new FileInfo(receipt).Length > 1024) return null;
        var info = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt));
        if (info is not { Length: > 0 and <= MaxBytes, Sha256.Length: 64 } ||
            info.Sha256.Any(c => !char.IsAsciiHexDigitLower(c)) ||
            info.Extension is not (".png" or ".jpg" or ".gif" or ".webp" or ".bmp")) return null;
        string file = Path.Combine(root, key + "-" + info.Sha256 + info.Extension);
        return SqliteConversationStore.IsManagedAttachment(file, root) && new FileInfo(file).Length == info.Length
            ? file : null;
    }

    private static string? RasterExtension(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes, false));
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 32_000_000) return null;
        string? extension = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => ".jpg", SKEncodedImageFormat.Png => ".png",
            SKEncodedImageFormat.Gif => ".gif", SKEncodedImageFormat.Webp => ".webp",
            SKEncodedImageFormat.Bmp => ".bmp", _ => null
        };
        if (extension == null) return null;
        using var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height);
        return codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success ? extension : null;
    }

    private async Task<byte[]?> DeviceAsync(string conversationId, string messageId, Target image,
        StoredMessage[]? branch, CancellationToken token)
    {
        if (branch == null)
        {
            if (runtime.Store.ReadSnapshot(conversationId) is not { } graph) return null;
            branch = DesktopRuntime.SelectedMessages(graph).ToArray();
        }
        int index = Array.FindIndex(branch, row => row.Id == messageId && row.ConversationId == conversationId);
        if (index < 0) return null;
        var visible = branch.Take(index + 1).Where(row => row.ConversationId == conversationId);
        if (FindCopy(runtime.Paths.Root, image, visible) is { } copy)
        {
            await using var stream = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }
        if (image.Server == "LOCAL SANDBOX" ||
            image.Server.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase)) return null;
        return await runtime.ReadConchPictureAsync(conversationId, image.Server, image.Path, token).ConfigureAwait(false);
    }

    private async Task<byte[]?> DownloadAsync(string address, CancellationToken token)
    {
        var uri = WebTransport.Validate(address, true);
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            // The dedicated handler dials only validated public addresses, including on each redirect.
            if (!uri.IsDefaultPort || uri.IsLoopback || uri.HostNameType == UriHostNameType.Unknown ||
                uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return null;
            using var response = await network.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } next) return null;
                uri = WebTransport.Validate(new Uri(uri, next).AbsoluteUri, true);
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > MaxBytes) return null;
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        return null;
    }
}
