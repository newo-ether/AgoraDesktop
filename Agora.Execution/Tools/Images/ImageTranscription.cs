using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public const string DefaultTranscriptionPrompt = "Please describe this image in detail. Include all visible text, data, charts, layout, and visual elements. Preserve the original language of any text shown.";

    private OpenAiChatConfiguration ConfigureImages(OpenAiChatConfiguration config)
    {
        config.ImagePolicy = () => ModelImagePolicy.From(Settings.Read().Element);
        JsonObject root;
        DesktopModelReference id;
        long connection;
        string? model;
        lock (automationGate)
        {
            root = ProviderRoot();
            if (root["imageTranscriptionEnabled"]?.GetValue<bool>() != true ||
                root["imageTranscriptionEnabledModels"] is not JsonArray models ||
                !models.Any(m => m?.GetValue<string>() == config.Model)) return config;
            model = Text(root, "imageTranscriptionModel");
            DesktopModelReference.TryParse(model ?? "", out id);
            connection = providerRevisions.GetValueOrDefault(id.Provider).Connection;
        }
        var source = Providers(root).FirstOrDefault(p => p.Name == id.Provider);
        OpenAiChatConfiguration? Resolve() => providerKeys.ReadPublished(Settings, current =>
        {
            lock (automationGate)
                if (Volatile.Read(ref exiting) != 0 || providerRevisions.GetValueOrDefault(id.Provider).Connection != connection)
                    return null;
            if (source == null || !ConnectionEdit.Matches(current, source) ||
                current["imageTranscriptionEnabled"]?.GetValue<bool>() != true ||
                current["imageTranscriptionEnabledModels"] is not JsonArray enabled ||
                !enabled.Any(m => m?.GetValue<string>() == config.Model) ||
                model != Text(current, "imageTranscriptionModel")) return null;
            return Catalog(current).Resolve(id, qualified: true);
        });
        var selected = Resolve();
        var prompt = Text(root, "imageTranscriptionPrompt");
        if (string.IsNullOrWhiteSpace(prompt)) prompt = DefaultTranscriptionPrompt;
        int batchSize = Math.Clamp(root["imageTranscriptionBatchSize"]?.GetValue<int>() ?? 3, 1, 10);
        config.Transcription = context => new ImageTranscription(context, () =>
        {
            if (selected != null && Resolve() is { } live && Volatile.Read(ref exiting) == 0 &&
                selected.AccountTransport?.Current?.Invoke() != false &&
                selected.Endpoint == live.Endpoint && selected.Protocol == live.Protocol &&
                selected.BearerToken == live.BearerToken &&
                (selected.AccountTransport is null) == (live.AccountTransport is null)) return selected;
            return null;
        }, MeteredClient(), prompt, batchSize);
        return config;
    }
}

public sealed partial class OpenAiChatConfiguration
{
    internal Func<ModelImagePolicy>? ImagePolicy { get; set; }
    internal Func<ExecutionContext, ImageTranscription>? Transcription { get; set; }
    internal ImageTranscription? PassTranscription { get; private set; }

    internal OpenAiChatConfiguration BeginImagePass(ExecutionContext context)
    {
        if (Transcription is null) return this;
        var pass = (OpenAiChatConfiguration)MemberwiseClone();
        pass.PassTranscription = Transcription(context);
        return pass;
    }
}

internal sealed class TranscriptionException(string message) : Exception(message);

internal class SavedImageDescriptions
{
    protected readonly Dictionary<(string Row, int Index), (int Count, string Text)> descriptions = new();
    internal bool TryRead(string row, int index, out (int Count, string Text) batch) =>
        descriptions.TryGetValue((row, index), out batch);
    internal void Restore(IEnumerable<StoredMessage> selected)
    {
        foreach (var row in selected)
        {
            if (row.Role != StoredMessageRole.Model || !row.Payload.Element.TryGetProperty("segments", out var segments)
                || segments.ValueKind != JsonValueKind.Array) continue;
            foreach (var segment in segments.EnumerateArray())
                if (segment.TryGetProperty("type", out var type) && type.GetString() == "transcription" &&
                    segment.TryGetProperty("transcribed", out var done) && done.ValueKind == JsonValueKind.True &&
                    segment.TryGetProperty("sourceId", out var id) && id.GetString() is { } source &&
                    segment.TryGetProperty("imageIndex", out var ordinal) && ordinal.TryGetInt32(out var index) &&
                    segment.TryGetProperty("content", out var content) && content.GetString() is { Length: > 0 } text)
                {
                    int count = segment.TryGetProperty("imageCount", out var countValue) && countValue.TryGetInt32(out var n)
                        ? Math.Clamp(n, 1, 10) : 1;
                    descriptions.TryAdd((source, index), (count, text));
                }
        }
    }
}

// Per-pass state. Only actual dispatch creates a session; estimates, UI and draft previews never issue requests.
internal sealed class ImageTranscription(ExecutionContext context, Func<OpenAiChatConfiguration?> resolve,
    OpenAiChatClient client, string prompt, int batchSize) : SavedImageDescriptions
{
    internal int BatchSize => batchSize;
    internal JsonArray Segments { get; } = [];
    internal JsonArray? PriorSegments { get; set; }

    internal async Task<string> DescribeAsync(string row, int index, IReadOnlyList<string> dataUris, CancellationToken token)
    {
        var config = resolve() ?? throw new TranscriptionException("Select an available image transcription model.");
        var segment = new JsonObject
        {
            ["type"] = "transcription", ["content"] = "…", ["sourceId"] = row, ["imageIndex"] = index, ["imageCount"] = dataUris.Count
        };
        Segments.Add(segment);
        async Task Publish()
        {
            token.ThrowIfCancellationRequested();
            var blocks = new JsonArray();
            if (PriorSegments is { Count: > 0 })
                foreach (var item in PriorSegments) blocks.Add(item?.DeepClone());
            foreach (var item in Segments) blocks.Add(item?.DeepClone());
            blocks.Add(new JsonObject { ["type"] = "answer", ["content"] = "" });
            var patch = new JsonObject { ["text"] = "", ["segments"] = blocks };
            if (!await context.CheckpointAsync(StoredMessageStatus.Transcribing,
                new JsonObjectPayload(patch.ToJsonString())).ConfigureAwait(false))
                throw new OperationCanceledException("Transcription lost its active pass.", token);
        }
        await Publish().ConfigureAwait(false);
        var parts = new List<object> { new { type = "text", text = prompt } };
        foreach (var url in dataUris) parts.Add(new { type = "image_url", image_url = new { url } });
        var input = JsonSerializer.SerializeToElement(new
        {
            model = config.ApiModel, stream = true,
            messages = new object[]
            {
                new { role = "system", content = "You are an image describer. Describe the given image in detail." },
                new { role = "user", content = parts }
            }
        });
        async Task<OpenAiChatRequest> BuildRequest(CancellationToken ct)
        {
            if (resolve() == null) throw new TranscriptionException("Select an available image transcription model.");
            var compiled = JsonNode.Parse(config.CompilePayload(input).GetRawText())!.AsObject();
            try { return await OpenAiChatContext.FinalizeRequestAsync(config, compiled, null, ct).ConfigureAwait(false); }
            catch (IOException error) { throw new TranscriptionException(error.Message); }
        }
        var text = new StringBuilder();
        bool completed = false;
        long last = 0;
        await foreach (var item in client.StreamWithRetryAsync(BuildRequest, token, reauthorize: config.AccountTransport?.ReauthorizeAsync).ConfigureAwait(false))
        {
            switch (item)
            {
                case ProviderStreamEvent.TextDelta delta: text.Append(delta.Text); break;
                case ProviderStreamEvent.Retrying: text.Clear(); last = 0; break;
                case ProviderStreamEvent.Completed: completed = true; continue;
                case ProviderStreamEvent.Failed: throw new TranscriptionException("The image transcription provider failed.");
                default: continue;
            }
            if (Environment.TickCount64 - last < 80) continue;
            segment["content"] = text.Length == 0 ? "…" : text.ToString();
            await Publish().ConfigureAwait(false);
            last = Environment.TickCount64;
        }
        var final = text.ToString().Trim();
        if (!completed || final.Length == 0) throw new TranscriptionException("Image transcription returned no text.");
        segment["content"] = final;
        segment["transcribed"] = true;
        await Publish().ConfigureAwait(false);
        descriptions[(row, index)] = (dataUris.Count, final);
        return final;
    }
}
