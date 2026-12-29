using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record ImageEndpoint(string Provider, string BaseUrl, string Model, bool Google, string Size)
{
    internal bool Account { get; init; }
    internal long Connection { get; init; }
}

internal static class ImageGenerationApi
{
    private static readonly string[] Options = ["quality", "background", "output_format", "output_compression",
        "input_fidelity", "response_format", "moderation", "seed"];
    private static readonly string[] Gemini = ["aspect_ratio", "image_size"];
    private const int MaxOutputBytes = 120 * 1024 * 1024;

    internal static JsonObjectPayload Schema(bool google)
    {
        static JsonObject Reference() => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Enabled local or Conch server name." },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute image path." }
            },
            ["required"] = new JsonArray("server", "path")
        };
        var fields = new JsonObject
        {
            ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "Image generation prompt or edit instruction." },
            ["images"] = new JsonObject { ["type"] = "array", ["items"] = Reference(), ["maxItems"] = 10 }
        };
        foreach (var name in google ? Gemini : Options.Concat(["size", "n"]))
            fields[name] = new JsonObject { ["type"] = name is "seed" or "output_compression" or "n" ? "integer" : "string" };
        if (!google)
        {
            fields["mask"] = Reference();
            fields["mask"]!["description"] = "Transparent PNG matching the first reference.";
            fields["n"]!["minimum"] = 1;
            fields["n"]!["maximum"] = 4;
            fields["output_compression"]!["minimum"] = 0;
            fields["output_compression"]!["maximum"] = 100;
        }
        return new(new JsonObject
        {
            ["type"] = "object", ["properties"] = fields, ["required"] = new JsonArray("prompt")
        }.ToJsonString());
    }

    private static string Required(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue field || !field.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("Missing or invalid image parameter " + key + ".");
        return value;
    }

    internal static Uri Endpoint(ImageEndpoint config, bool edit)
    {
        string root = config.BaseUrl.TrimEnd('/');
        if (config.Google)
        {
            if (!Regex.IsMatch(root, @"/v1(beta|alpha)?$")) root += "/v1beta";
            string model = config.Model.StartsWith("models/", StringComparison.Ordinal) ? config.Model[7..] : config.Model;
            if (!Regex.IsMatch(model, @"\A[A-Za-z0-9._-]+\z")) throw new InvalidDataException("Invalid Gemini image model ID.");
            return new Uri($"{root}/models/{model}:generateContent");
        }
        if (config.Provider.Replace(" ", "").Contains("openrouter", StringComparison.OrdinalIgnoreCase) ||
            new Uri(root).Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)) return new Uri(root + "/images");
        return new Uri(root + (edit ? "/images/edits" : "/images/generations"));
    }

    private static JsonObject Validate(JsonObject args, ImageEndpoint config)
    {
        var prompt = Required(args, "prompt");
        var count = args["n"]?.GetValue<int>() ?? 1;
        if (count is < 1 or > 4 || config.Google && count != 1)
            throw new InvalidDataException("Image count must be 1–4 for OpenAI or 1 for Gemini.");
        if (args["images"] is not null and not JsonArray || args["images"] is JsonArray { Count: > 10 })
            throw new InvalidDataException("Supply at most 10 image references.");
        if (args["mask"] is not null && args["images"] is not JsonArray { Count: > 0 })
            throw new InvalidDataException("A mask requires a reference image.");
        if ((config.Google ? Options.Concat(["mask", "size"]) : Gemini).Any(key => args[key] is not null))
            throw new InvalidDataException("Unsupported image parameter for the selected protocol.");
        if (args["output_compression"]?.GetValue<int>() is < 0 or > 100)
            throw new InvalidDataException("output_compression must be 0–100.");
        _ = args["seed"]?.GetValue<long>();
        var data = new JsonObject { ["prompt"] = prompt };
        if (!config.Google)
        {
            data["model"] = config.Model;
            data["size"] = args["size"] is null ? config.Size : Required(args, "size");
            data["n"] = count;
        }
        foreach (string name in config.Google ? Gemini : Options)
        {
            if (args[name] is null) continue;
            if (name is not ("output_compression" or "seed")) Required(args, name);
            data[name] = args[name]!.DeepClone();
        }
        return data;
    }

    private static HttpContent Body(JsonObject data, bool google, List<ModelImage> references, ModelImage? mask)
    {
        if (google)
        {
            var parts = new JsonArray(new JsonObject { ["text"] = data["prompt"]!.DeepClone() });
            foreach (var image in references)
                parts.Add(new JsonObject { ["inlineData"] = new JsonObject
                    { ["mimeType"] = image.Mime, ["data"] = Convert.ToBase64String(image.Bytes) } });
            var settings = new JsonObject { ["responseModalities"] = new JsonArray("TEXT", "IMAGE") };
            var imageConfig = new JsonObject();
            if (data["aspect_ratio"] is { } ratio) imageConfig["aspectRatio"] = ratio.DeepClone();
            if (data["image_size"] is { } size) imageConfig["imageSize"] = size.DeepClone();
            if (imageConfig.Count != 0) settings["imageConfig"] = imageConfig;
            data = new JsonObject
            {
                ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
                ["generationConfig"] = settings
            };
        }
        if (google || references.Count == 0) return new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json");
        var body = new MultipartFormDataContent();
        foreach (var entry in data) body.Add(new StringContent(entry.Value!.ToString()), entry.Key);
        void Add(ModelImage image, string field, string name)
        {
            var part = new ByteArrayContent(image.Bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue(image.Mime);
            body.Add(part, field, name + image.Extension);
        }
        for (int i = 0; i < references.Count; i++) Add(references[i], "image[]", "reference_" + i);
        if (mask is not null) Add(mask, "mask", "mask");
        return body;
    }

    private static IEnumerable<JsonObject> Payloads(JsonObject response, bool google)
    {
        if (!google) return (response["data"] as JsonArray ?? []).OfType<JsonObject>();
        return (response["candidates"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(c => c["content"]?["parts"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(p => p["thought"]?.GetValue<bool>() != true)
            .Select(p => p["inlineData"] ?? p["inline_data"]).OfType<JsonObject>()
            .Where(data => (data["mimeType"] ?? data["mime_type"])?.GetValue<string>()?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static async Task<byte[]> ReadAsync(HttpClient http, HttpRequestMessage request, int maximum, CancellationToken token)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException($"Image API HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("Image response exceeds the limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var bytes = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(bytes, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > maximum) throw new InvalidDataException("Image response exceeds the limit.");
            buffer.Write(bytes, 0, count);
        }
        return buffer.ToArray();
    }

    internal static async Task<AgentToolResult> GenerateAsync(HttpClient http, ImageEndpoint config, string? key, JsonElement input,
        ModelImagePolicy policy, Func<string, string, CancellationToken, Task<byte[]>> readSource,
        Func<bool> publishLocal, CancellationToken token, Action revalidateAfterRead)
    {
        // Browser sign-in grants chat and model-list access. Neither an OAuth
        // token nor a same-name API key grants access to the Images API.
        if (config.Account)
            throw new InvalidDataException("Image generation is unavailable for this account. Select an API provider.");
        var args = JsonNode.Parse(input.GetRawText())!.AsObject();
        var data = Validate(args, config);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        token = deadline.Token;
        async Task<ModelImage> Load(JsonNode? item, bool mask = false)
        {
            if (item is not JsonObject obj) throw new InvalidDataException("A reference must contain server and path.");
            var bytes = await readSource(Required(obj, "server"), Required(obj, "path"), token).ConfigureAwait(false);
            return policy.Prepare(bytes, mask);
        }
        var sources = new List<ModelImage>();
        foreach (var reference in args["images"] as JsonArray ?? []) sources.Add(await Load(reference).ConfigureAwait(false));
        var mask = args["mask"] is null ? null : await Load(args["mask"], true).ConfigureAwait(false);
        if (mask is not null && (mask.Width != sources[0].Width || mask.Height != sources[0].Height))
            throw new InvalidDataException("Mask and reference dimensions differ.");
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(config, sources.Count > 0))
        {
            Content = Body(data, config.Google, sources, mask)
        };
        if (!string.IsNullOrEmpty(key))
        {
            if (config.Google) request.Headers.Add("x-goog-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        // Reading references may have waited on another device. Check the
        // original authorization again before sending any image bytes.
        if (sources.Count > 0) revalidateAfterRead();
        // A generation POST can incur costs. Never replay an uncertain outcome.
        var response = await ReadAsync(http, request, MaxOutputBytes, token).ConfigureAwait(false);
        var payloads = Payloads(JsonNode.Parse(response)!.AsObject(), config.Google).ToArray();
        if (payloads.Length is 0 or > 4) throw new InvalidDataException("The endpoint must return one to four final images.");
        var images = new List<ToolImage>();
        bool local = publishLocal();
        foreach (var item in payloads)
        {
            token.ThrowIfCancellationRequested();
            string? encoded = (item["b64_json"] ?? item["data"])?.GetValue<string>();
            byte[] bytes;
            if (!string.IsNullOrWhiteSpace(encoded))
            {
                if (encoded.Length > (ModelImagePolicy.Limit + 2) / 3 * 4) throw new InvalidDataException("Image exceeds 20 MiB.");
                bytes = Convert.FromBase64String(encoded);
            }
            else
            {
                if (!Uri.TryCreate(Required(item, "url"), UriKind.Absolute, out var url) ||
                    url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0)
                    throw new InvalidDataException("Invalid image download URL.");
                using var get = new HttpRequestMessage(HttpMethod.Get, url);
                bytes = await ReadAsync(http, get, ModelImagePolicy.Limit, token).ConfigureAwait(false);
            }
            images.Add(new ToolImage(bytes, "image/unknown", "generated_image", local));
        }
        return new AgentToolResult(JsonSerializer.Serialize(new
        {
            type = "image_generation", status = "ok", count = images.Count,
            protocol = config.Google ? "google" : "openai", model = config.Model,
            operation = sources.Count > 0 ? "edit" : "generate"
        }), Images: images);
    }
}
