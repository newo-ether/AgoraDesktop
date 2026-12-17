using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal static class VoiceTransport
{
    internal static void Validate(VoiceProfile p)
    {
        if (!p.Cloud || !Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || string.IsNullOrWhiteSpace(p.Model))
            throw new ArgumentException("Enter a valid base URL and model ID.");
    }

    private static HttpRequestMessage Post(VoiceProfile p, string? key, string route, HttpContent body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, p.BaseUrl.Trim().TrimEnd('/') + "/" + route) { Content = body };
        if (!string.IsNullOrWhiteSpace(key))
        {
            if (p.Protocol == "gemini") request.Headers.Add("x-goog-api-key", key);
            else if (p.Protocol == "elevenlabs") request.Headers.Add("xi-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue(p.Protocol == "deepgram" ? "Token" : "Bearer", key);
        }
        return request;
    }

    private static HttpContent Binary(byte[] bytes) => new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } };
    private static string CleanModel(string model) => model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model;
    private static string[] Terms(string text) => text.Split([',', '，', '\n', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct().ToArray();

    internal static HttpRequestMessage RecognitionRequest(VoiceProfile p, string? key, byte[] wav)
    {
        Validate(p);
        string language = p.PrimaryLanguage, model = p.Model;
        var terms = Terms(p.Vocabulary);
        switch (p.Protocol)
        {
            case "deepgram":
                string query = $"model={Uri.EscapeDataString(model)}&smart_format=true&punctuate=true&language=" +
                    Uri.EscapeDataString(p.Language == "" ? "multi" : p.Language) +
                    string.Concat(terms.Select(term => "&keyterm=" + Uri.EscapeDataString(term)));
                return Post(p, key, "listen?" + query, Binary(wav));
            case "gemini":
                var audio = Convert.ToBase64String(wav);
                if (model.Contains("transcribe", StringComparison.OrdinalIgnoreCase))
                {
                    var parameters = new JsonObject { ["language_codes"] = p.Language.Length == 0 ? new JsonArray() : new JsonArray(p.Language) };
                    if (terms.Length > 0) parameters["custom_vocabulary"] = JsonSerializer.SerializeToNode(terms);
                    return Post(p, key, "interactions", JsonContent.Create(new
                    {
                        model = "models/" + CleanModel(model),
                        input = new[] { new { type = "audio", data = audio, mime_type = "audio/wav" } },
                        generation_config = new { transcription_config = parameters }
                    }));
                }
                var text = "Transcribe the speech in this audio verbatim. Reply with the transcript only, with no commentary. If there is no speech, reply with an empty message."
                    + (p.Language == "" ? "" : $" The expected language is {p.Language}.")
                    + (terms.Length == 0 ? "" : $" Terms that may appear: {string.Join(", ", terms)}.");
                object[] parts = [new { text }, new { inline_data = new { mime_type = "audio/wav", data = audio } }];
                return Post(p, key, $"models/{Uri.EscapeDataString(CleanModel(model))}:generateContent",
                    JsonContent.Create(new { contents = new[] { new { role = "user", parts } } }));
            case "dashscope":
                var messages = new List<object>();
                if (terms.Length > 0) messages.Add(new { role = "system", content = new[] { new { text = string.Join(", ", terms) } } });
                messages.Add(new { role = "user", content = new[] { new { type = "input_audio",
                    input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wav) } } } });
                var options = new JsonObject { ["enable_itn"] = true };
                if (language.Length > 0) options["language"] = language;
                return Post(p, key, "chat/completions", JsonContent.Create(new { model, messages, stream = false, asr_options = options }));
            case "deepseek":
            case "elevenlabs":
            case "openai":
                var form = new MultipartFormDataContent { { Binary(wav), "file", "speech.wav" } };
                void Add(string field, string value) { if (value != "") form.Add(new StringContent(value), field); }
                if (p.Protocol == "deepseek") return Post(p, key, "tools/asr", form);
                if (p.Protocol == "elevenlabs")
                {
                    Add("model_id", model); Add("tag_audio_events", "false"); Add("language_code", language);
                    foreach (string term in terms) Add("keyterms", term);
                    return Post(p, key, "speech-to-text", form);
                }
                Add("model", model); Add("response_format", "json");
                if (model.StartsWith("gpt-transcribe", StringComparison.Ordinal))
                {
                    Add("languages[]", language);
                    foreach (var term in terms) Add("keywords[]", term);
                }
                else { Add("language", language); Add("prompt", string.Join(", ", terms)); }
                return Post(p, key, "audio/transcriptions", form);
            default: throw new NotSupportedException("Unknown speech protocol.");
        }
    }

    private static IEnumerable<JsonNode> ArrayItems(JsonNode? node) => node is JsonArray items ? items.OfType<JsonObject>() : [];

    internal static string Transcript(string protocol, JsonNode root)
    {
        string? text = protocol switch
        {
            "gemini" => root["output_text"]?.GetValue<string>()
                ?? Join(ArrayItems(root["steps"]).Where(n => n["type"]?.ToString() is null or "model_output").SelectMany(n => ArrayItems(n["content"])))
                ?? Join(ArrayItems(root["outputs"]))
                ?? Join(ArrayItems(ArrayItems(root["candidates"]).FirstOrDefault()?["content"]?["parts"]).Where(n => n["thought"]?.ToString() != "true")),
            "dashscope" => root["choices"]?[0]?["message"]?["content"]?.GetValue<string>(),
            "deepgram" => root["results"]?["channels"]?[0]?["alternatives"]?[0]?["transcript"]?.GetValue<string>(),
            _ => root["text"]?.GetValue<string>()
        };
        return text?.Trim() ?? throw new InvalidDataException("Response has no transcript.");

        static string? Join(IEnumerable<JsonNode> source)
        {
            var values = source.Select(node => node["text"]?.GetValue<string>()).OfType<string>().ToArray();
            return values.Length == 0 ? null : string.Concat(values);
        }
    }

    public static async Task<string> TranscribeAsync(HttpClient http, VoiceProfile profile, string? key, byte[] wav, CancellationToken token)
    {
        using var request = RecognitionRequest(profile, key, wav);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4_000_000, timeout.Token).ConfigureAwait(false);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        return Transcript(profile.Protocol, json ?? throw new InvalidDataException());
    }

    internal static HttpRequestMessage SynthesisRequest(VoiceProfile p, string? key, string text)
    {
        Validate(p);
        var model = p.Model;
        string Voice(string fallback) => string.IsNullOrWhiteSpace(p.Voice) ? fallback : p.Voice;
        switch (p.Protocol)
        {
            case "deepseek":
                return Post(p, key, "tools/tts", JsonContent.Create(new { text, voice_id = Voice("stella"), format = "pcm", filter_markdown = true }));
            case "elevenlabs":
                var eleven = new JsonObject { ["text"] = text, ["model_id"] = model };
                if (p.Speed != 1) eleven["voice_settings"] = new JsonObject { ["speed"] = p.Speed };
                return Post(p, key, "text-to-speech/" + Uri.EscapeDataString(Voice("JBFqnCBsd6RMkjVDRZzb")) +
                    "/stream?output_format=pcm_24000", JsonContent.Create(eleven));
            case "dashscope":
                var language = p.PrimaryLanguage switch
                {
                    "zh" or "yue" => "Chinese", "en" => "English", "ja" => "Japanese", "ko" => "Korean",
                    "fr" => "French", "de" => "German", "es" => "Spanish", "ru" => "Russian", _ => "Auto"
                };
                var dash = Post(p, key, "services/aigc/multimodal-generation/generation",
                    JsonContent.Create(new { model, input = new { text, voice = Voice("Cherry"), language_type = language } }));
                dash.Headers.Add("X-DashScope-SSE", "enable");
                return dash;
            case "gemini":
                string name = CleanModel(model);
                if (name.StartsWith("gemini-3.8", StringComparison.OrdinalIgnoreCase))
                    return Post(p, key, "interactions", JsonContent.Create(new
                    {
                        model = name, stream = true,
                        input = new[] { new { type = "user_input", content = new[] { new { type = "text", text } } } },
                        response_format = new { type = "audio", mime_type = "audio/l16", sample_rate = 24000 },
                        generation_config = new { speech_config = new[] { new { voice = Voice("Kore") } } }
                    }));
                return Post(p, key, $"models/{Uri.EscapeDataString(name)}:generateContent", JsonContent.Create(new
                {
                    contents = new[] { new { parts = new[] { new { text } } } },
                    generationConfig = new { responseModalities = new[] { "AUDIO" },
                        speechConfig = new { voiceConfig = new { prebuiltVoiceConfig = new { voiceName = Voice("Kore") } } } }
                }));
            case "openai":
                var openAi = new JsonObject { ["model"] = model, ["input"] = text, ["voice"] = Voice("alloy"), ["response_format"] = "pcm" };
                if (p.Speed != 1) openAi["speed"] = p.Speed;
                return Post(p, key, "audio/speech", JsonContent.Create(openAi));
            default: throw new NotSupportedException("Unknown speech protocol.");
        }
    }

    private static string? AudioData(JsonNode root)
    {
        if (root["delta"]?["type"]?.ToString() == "audio") return root["delta"]?["data"]?.ToString();
        foreach (var item in ArrayItems(root["steps"]).SelectMany(n => ArrayItems(n["content"])))
            if (item["type"]?.ToString() == "audio") return item["data"]?.ToString();
        foreach (var part in ArrayItems(root["candidates"]).SelectMany(n => ArrayItems(n["content"]?["parts"])))
            if ((part["inlineData"] ?? part["inline_data"])?["data"]?.ToString() is { Length: > 0 } audio) return audio;
        return root["output"]?["audio"]?["data"]?.ToString();
    }

    // DashScope may send only a signed download URL. Do not forward the API key or follow arbitrary URLs.
    private static async Task<byte[]> FetchWaveAsync(HttpClient http, VoiceProfile profile, string url, CancellationToken token)
    {
        var origin = new Uri(profile.BaseUrl);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "https" ||
            target.UserInfo != "" || target.Fragment != "" ||
            !(target.Authority == origin.Authority || target.IsDefaultPort && target.Host.EndsWith(".aliyuncs.com", StringComparison.Ordinal)))
            throw new InvalidDataException("Unexpected speech audio origin.");
        using var download = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        download.EnsureSuccessStatusCode();
        await download.Content.LoadIntoBufferAsync(48_000_000, token).ConfigureAwait(false);
        byte[] bytes = await download.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return bytes.AsSpan().StartsWith("RIFF"u8) ? bytes : throw new InvalidDataException("WAV audio required.");
    }

    public static async IAsyncEnumerable<byte[]> SynthesizeAsync(HttpClient http, VoiceProfile profile, string? key, string text,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var request = SynthesisRequest(profile, key, text);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is "audio/mpeg" or "audio/mp3" or "audio/ogg" or "audio/opus" or "audio/aac" or "audio/mp4" or "audio/flac")
            throw new InvalidDataException("PCM or WAV audio required.");
        if (mime == "text/event-stream")
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            long total = 0;
            bool receivedAudio = false;
            string? fallbackUrl = null;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if ((total += line.Length) > 64_000_000) throw new InvalidDataException("Speech response is too large.");
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data is "" or "[DONE]") continue;
                if (JsonNode.Parse(data) is not { } node) continue;
                if (AudioData(node) is { Length: > 0 } audio)
                {
                    receivedAudio = true;
                    yield return Convert.FromBase64String(audio);
                }
                else if (profile.Protocol == "dashscope" && node["output"]?["audio"]?["url"]?.ToString() is { Length: > 0 } url)
                    fallbackUrl = url;
            }
            if (!receivedAudio && fallbackUrl != null)
                yield return await FetchWaveAsync(http, profile, fallbackUrl, ct).ConfigureAwait(false);
            yield break;
        }
        if (mime == "application/json" || profile.Protocol is "gemini" or "dashscope")
        {
            await response.Content.LoadIntoBufferAsync(64_000_000, ct).ConfigureAwait(false);
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (root is not null && AudioData(root) is { Length: > 0 } audio)
                yield return Convert.FromBase64String(audio);
            else if (profile.Protocol == "dashscope" && root?["output"]?["audio"]?["url"]?.ToString() is { Length: > 0 } url)
                yield return await FetchWaveAsync(http, profile, url, ct).ConfigureAwait(false);
            yield break;
        }
        using var binary = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[16384];
        int count;
        while ((count = await binary.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            yield return buffer.AsSpan(0, count).ToArray();
    }
}
