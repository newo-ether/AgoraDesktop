using System.Buffers;
using System.Text.Json;
using SkiaSharp;

namespace Agora.Execution;

internal static class ImageTokenEstimate
{
    internal static int Count(JsonElement part, ModelTokenCosts costs)
    {
        if (part.TryGetProperty("image_url", out var field))
        {
            if (field.ValueKind == JsonValueKind.Object) field.TryGetProperty("url", out field);
            if (field.ValueKind == JsonValueKind.String && field.GetString() is { } uri)
            {
                if (uri.StartsWith("agora-image-estimate:", StringComparison.Ordinal))
                {
                    var fields = uri.Split(':');
                    if (fields.Length == 3 && int.TryParse(fields[1], out int width) && int.TryParse(fields[2], out int height))
                        return costs.Image(width, height);
                }
                else if (uri.StartsWith("data:image/", StringComparison.Ordinal) && uri.IndexOf(',') is > 0 and < 64)
                {
                    var encoded = uri.AsSpan(uri.IndexOf(',') + 1);
                    var buffer = ArrayPool<byte>.Shared.Rent(HeaderSize);
                    try
                    {
                        if (Convert.TryFromBase64Chars(encoded[..Math.Min(encoded.Length, HeaderSize / 3 * 4)], buffer, out int length)
                            && ReadSize(buffer, length) is { } info)
                            return costs.Image(info.Width, info.Height);
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
                }
            }
        }
        return costs.Image(null, null);
    }

    // Read only the header of an already validated managed file. Never decode pixels for the ring.
    private const int HeaderSize = 65536;
    internal static string Preview(string? path)
    {
        const string marker = "agora-image-estimate";
        if (path == null) return marker;
        var buffer = ArrayPool<byte>.Shared.Rent(HeaderSize);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 20 * 1024 * 1024) return marker;
            int length = stream.ReadAtLeast(buffer.AsSpan(0, HeaderSize), HeaderSize, throwOnEndOfStream: false);
            return ReadSize(buffer, length) is { } info ? $"{marker}:{info.Width}:{info.Height}" : marker;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return marker; }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static SKImageInfo? ReadSize(byte[] input, int length)
    {
        if (length < 12) return null;
        using var data = new MemoryStream(input, 0, length, writable: false);
        using var codec = SKCodec.Create(data);
        return codec?.Info;
    }
}
