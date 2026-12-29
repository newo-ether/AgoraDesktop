using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed class ImagePreferences
{
    private readonly DesktopSettingsStore store;
    public SettingToggle Generation { get; }
    public SettingToggle Transcription { get; }
    public SettingValue<string?> Generator { get; }
    public SettingValue<string?> Transcriber { get; }
    public SettingValue<string?> Size { get; }
    public SettingValue<string?> Prompt { get; }
    public SettingValue<string?> QualityMode { get; }
    public SettingValue<int> LongEdge { get; }
    public SettingValue<int> JpegQuality { get; }
    public SettingValue<int> BatchSize { get; }

    internal ImagePreferences(DesktopSettingsStore store)
    {
        this.store = store;
        Generation = new(store, "imageGenEnabled", false);
        Transcription = new(store, "imageTranscriptionEnabled", false);
        Generator = new(store, "imageGenModel", null);
        Transcriber = new(store, "imageTranscriptionModel", null);
        Size = new(store, "imageGenSize", null);
        Prompt = new(store, "imageTranscriptionPrompt", null, value => string.IsNullOrWhiteSpace(value) ? null : value);
        QualityMode = new(store, "imageQualityMode", null);
        LongEdge = new(store, "imageQualityMaxLongEdge", 2048, n => Math.Clamp(n, 128, 8192));
        JpegQuality = new(store, "imageQualityJpegQuality", 80, n => Math.Clamp(n, 1, 100));
        BatchSize = new(store, "imageTranscriptionBatchSize", 3, n => Math.Clamp(n, 1, 10));
    }

    private static HashSet<string> Models(JsonNode? models) =>
        (models as JsonArray ?? []).OfType<JsonValue>().Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

    public IReadOnlySet<string> CustomModels() => Models(JsonNode.Parse(store.Read().Json)!["customModels"]);
    public IReadOnlySet<string> Targets() => Models(JsonNode.Parse(store.Read().Json)!["imageTranscriptionEnabledModels"]);

    public void ChangeTargets(IEnumerable<string> additions, string? remove = null)
    {
        var added = additions.ToArray();
        store.Update(root =>
        {
            var next = Models(root["imageTranscriptionEnabledModels"]);
            if (remove != null) next.Remove(remove);
            next.UnionWith(added);
            root["imageTranscriptionEnabledModels"] = new JsonArray(next.Order(StringComparer.Ordinal)
                .Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
        });
    }
}
