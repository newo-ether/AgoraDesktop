using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Agora.Execution;

internal sealed record ModelImage(byte[] Bytes, string Mime, int Width, int Height)
{
    public string Extension => Mime == "image/png" ? ".png" : ".jpg";
}

internal sealed record ModelImagePolicy(int Edge = 2048, int Quality = 80)
{
    internal const int Limit = 20 * 1024 * 1024;
    internal static ModelImagePolicy From(JsonElement preferences)
    {
        int Value(string key, int fallback) => preferences.TryGetProperty(key, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;
        return (preferences.TryGetProperty("imageQualityMode", out var mode) ? mode.ToString() : null) switch
        {
            "light" => new(1024, 75),
            "high" => new(4096, 95),
            "custom" => new(Math.Clamp(Value("imageQualityMaxLongEdge", 2048), 128, 8192),
                Math.Clamp(Value("imageQualityJpegQuality", 80), 1, 100)),
            _ => new()
        };
    }

    internal ModelImage Prepare(byte[] bytes, bool mask = false)
    {
        if (bytes.Length is 0 or > Limit) throw new InvalidDataException("Image size must be within 20 MiB.");
        using var memory = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(memory) ?? throw new InvalidDataException("Unsupported image.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 100_000_000)
            throw new InvalidDataException("Image exceeds the pixel limit.");
        bool alpha = info.AlphaType != SKAlphaType.Opaque;
        if (mask && (!alpha || codec.EncodedFormat != SKEncodedImageFormat.Png))
            throw new InvalidDataException("A mask must be a transparent PNG.");
        float scale = Math.Min(1f, Edge / (float)Math.Max(info.Width, info.Height));
        int w = Math.Max(1, (int)Math.Round(info.Width * scale)), h = Math.Max(1, (int)Math.Round(info.Height * scale));
        var size = codec.GetScaledDimensions(scale);
        using var decoded = new SKBitmap(size.Width, size.Height, SKColorType.Bgra8888, alpha ? SKAlphaType.Premul : SKAlphaType.Opaque);
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Incomplete or invalid image.");
        var origin = codec.EncodedOrigin;
        bool rotate = origin >= SKEncodedOrigin.LeftTop;
        using var output = new SKBitmap(rotate ? h : w, rotate ? w : h, SKColorType.Bgra8888, alpha ? SKAlphaType.Premul : SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(output))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(output.Width / 2f, output.Height / 2f);
            canvas.RotateDegrees(origin switch
            {
                SKEncodedOrigin.BottomRight or SKEncodedOrigin.BottomLeft => 180,
                SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom => 90,
                SKEncodedOrigin.LeftBottom or SKEncodedOrigin.LeftTop => -90,
                _ => 0
            });
            if (origin is SKEncodedOrigin.TopRight or SKEncodedOrigin.BottomLeft or SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom)
                canvas.Scale(-1, 1);
            using var image = SKImage.FromBitmap(decoded);
            canvas.DrawImage(image, SKRect.Create(-w / 2f, -h / 2f, w, h), new SKSamplingOptions(SKFilterMode.Linear));
        }
        using var encoded = output.Encode(alpha ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, Quality);
        if (encoded is null || encoded.Size is 0 or > Limit) throw new InvalidDataException("Prepared image exceeds 20 MiB.");
        return new(encoded.ToArray(), alpha ? "image/png" : "image/jpeg", output.Width, output.Height);
    }
}

public sealed partial class DesktopRuntime
{
    public async Task<PreparedDraftImage> PrepareDraftImageAsync(string source, string directory, CancellationToken token)
    {
        var policy = ModelImagePolicy.From(Settings.Read().Element);
        var bytes = await File.ReadAllBytesAsync(source, token).ConfigureAwait(false);
        var image = policy.Prepare(bytes);
        var path = Path.Combine(directory, "ready" + image.Extension);
        await File.WriteAllBytesAsync(path, image.Bytes, token).ConfigureAwait(false);
        return new(path, Path.GetFileName(source), image.Width, image.Height);
    }
}

// Only prepared artifacts reach provider projection. Keep editable generated outputs separate.
internal sealed class ToolImageBatch : IDisposable
{
    private readonly List<string> files = [];
    private bool accepted;
    internal JsonArray Metadata { get; } = [];
    internal void Accept() => accepted = Metadata.Count > 0;
    public void Dispose()
    {
        if (accepted) return;
        foreach (var path in files) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal async Task<AgentToolResult> PrepareAsync(AgentToolResult result, OpenAiChatConfiguration config,
        bool generated, CancellationToken token)
    {
        if (result.IsError || result.Images is not { Count: > 0 } images) return result;
        if (config.MediaRoot is not { } root) return new("Tool image storage is unavailable.", true);
        var policy = config.ImagePolicy?.Invoke() ?? new();
        var outputs = new JsonArray();
        try
        {
            foreach (var value in images)
            {
                token.ThrowIfCancellationRequested();
                var image = policy.Prepare(value.Bytes);
                string name = Guid.NewGuid().ToString("N") + image.Extension;
                async Task<string> Save(string folder)
                {
                    var directory = Directory.CreateDirectory(Path.Combine(root, folder));
                    for (var current = directory; current is not null; current = current.Parent)
                        if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid media folder.");
                    var path = Path.Combine(directory.FullName, name);
                    await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    files.Add(path);
                    await stream.WriteAsync(image.Bytes, token).ConfigureAwait(false);
                    return path;
                }
                var artifact = new JsonObject
                {
                    ["path"] = await Save("tool-media").ConfigureAwait(false),
                    ["mimeType"] = image.Mime, ["sizeBytes"] = image.Bytes.Length, ["width"] = image.Width, ["height"] = image.Height,
                    ["previewOnly"] = value.PreviewOnly
                };
                if (generated && value.PreviewOnly)
                {
                    string path = await Save("generated").ConfigureAwait(false);
                    outputs.Add(new JsonObject { ["server"] = LocalShellTools.ServerName, ["path"] = path, ["mime_type"] = image.Mime,
                        ["size_bytes"] = image.Bytes.Length, ["width"] = image.Width, ["height"] = image.Height });
                }
                Metadata.Add(artifact);
            }
            if (outputs.Count == 0) return result;
            var info = JsonNode.Parse(result.Content)!.AsObject();
            info["images"] = outputs;
            return result with { Content = info.ToJsonString() };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Metadata.Clear();
            return new("Tool images could not be prepared.", true);
        }
    }
}
