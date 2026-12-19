using System.Text.Json.Nodes;

namespace Agora.Execution;

// Desktop DeepSeek annotation replay: the provider stream keeps provider-shaped citation objects
// ({provider, url, title, start, end, text}) on response items. They persist as the same
// version 1 "citation" segments CitationPolicy owns on Android.
public static class AnswerCitations
{
    internal static void WriteSegments(JsonObject payload, JsonArray incoming)
    {
        string answerText = payload["text"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var records = new List<CitationRecord>();
        foreach (var item in incoming.OfType<JsonObject>())
        {
            var anchors = new List<CitationAnchor>();
            if (Integer(item, "start") is { } start && Integer(item, "end") is { } end &&
                String(item, "text") is { Length: > 0 } cited)
                anchors.Add(new CitationAnchor(start, end, cited));
            if (CitationPolicy.Create(String(item, "provider") ?? "deepseek", "url", String(item, "title"),
                String(item, "url"), anchors: anchors, answerText: answerText) is { } record)
                records.Add(record);
        }
        if (payload["segments"] is not JsonArray segments)
            payload["segments"] = segments = new JsonArray();
        foreach (var record in CitationPolicy.Deduplicate(records, answerText))
            segments.Add(new JsonObject { ["type"] = "citation", ["content"] = CitationPolicy.Encode(record) });
    }

    private static string? String(JsonObject item, string key) =>
        item[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static int? Integer(JsonObject item, string key) =>
        item[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
