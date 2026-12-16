using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

// The common context uses Chat text/image parts; each wire protocol owns its native shape.
internal static class ProviderImageContent
{
    internal static JsonArray Responses(JsonElement content, string? role) => Map(content, (mime, data) =>
        new JsonObject { ["type"] = "input_image", ["image_url"] = "data:" + mime + ";base64," + data, ["detail"] = "auto" },
        text => new JsonObject { ["type"] = role == "assistant" ? "output_text" : "input_text", ["text"] = text });

    internal static JsonArray Anthropic(JsonElement content) => Map(content, (mime, data) =>
        new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mime, ["data"] = data } },
        text => new JsonObject { ["type"] = "text", ["text"] = text });

    internal static JsonArray Gemini(JsonElement content) => Map(content, (mime, data) =>
        new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = mime, ["data"] = data } }, text => new JsonObject { ["text"] = text });

    internal static (string Mime, string Data) Image(JsonElement part)
    {
        string url = part.GetProperty("image_url").GetProperty("url").GetString()!;
        int marker = url.IndexOf(";base64,", StringComparison.Ordinal);
        if (!url.StartsWith("data:image/", StringComparison.Ordinal) || marker < 11 || marker + 8 >= url.Length)
            throw new ArgumentException("Provider image must contain owned base64 data.");
        return (url[5..marker], url[(marker + 8)..]);
    }

    private static JsonArray Map(JsonElement content, Func<string, string, JsonObject> image, Func<string, JsonObject> text)
    {
        var parts = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            switch (part.GetProperty("type").GetString())
            {
                case "text":
                    string value = part.GetProperty("text").GetString()!;
                    if (!string.IsNullOrWhiteSpace(value)) parts.Add(text(value));
                    break;
                case "image_url":
                    var (mime, data) = Image(part); parts.Add(image(mime, data)); break;
                default: throw new ArgumentException("Unsupported Provider content part.");
            }
        }
        return parts;
    }
}
