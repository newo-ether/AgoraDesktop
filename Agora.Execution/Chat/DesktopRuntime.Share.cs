using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private static string? ShareField(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    // Android ConversationForkShareService.kt attachmentSummary.
    private static string? AttachmentSummary(JsonElement payload)
    {
        var names = new List<string>();
        if (ShareField(payload, "attachmentMeta") is { Length: > 0 } raw)
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                        if (ShareField(item, "file_name") is { } name && !string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
            catch (JsonException) { }
        }
        int images = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("images", out var list) &&
            list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
        if (names.Count == 0 && images == 0) return null;
        var parts = new List<string>();
        if (names.Count > 0) parts.Add("Attachments: " + string.Join(", ", names));
        if (images > 0) parts.Add("Images: " + images);
        return string.Join("\n", parts);
    }

    // Android ConversationForkShareService.kt formatShareText: synthetic rows are skipped, model
    // rows read answer/transcription segments and fall back to the row text when no answer
    // segment exists, and an error row becomes ## Error.
    internal static string FormatShareText(string title, IEnumerable<StoredMessage> rows)
    {
        var blocks = new List<string>();
        if (title.Trim() is { Length: > 0 } heading) blocks.Add("# " + heading);
        foreach (var row in rows)
        {
            if (ProtocolRow(row)) continue;
            var payload = row.Payload.Element;
            string text = ChatPath.MessageText(row).Trim();
            if (row.Role == StoredMessageRole.User)
            {
                string? summary = AttachmentSummary(payload);
                string body = (text + (summary is null ? "" : (text.Length > 0 ? "\n\n" : "") + summary)).Trim();
                if (body.Length > 0) blocks.Add("## User\n\n" + body);
            }
            else if (row.Role == StoredMessageRole.Model)
            {
                bool includedAnswer = false;
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("segments", out var segments) &&
                    segments.ValueKind == JsonValueKind.Array)
                    foreach (var segment in segments.EnumerateArray())
                    {
                        string kind = ShareField(segment, "type") ?? "";
                        if (kind is not ("answer" or "transcription")) continue;
                        if (ShareField(segment, "content")?.Trim() is not { Length: > 0 } body) continue;
                        if (kind == "answer") includedAnswer = true;
                        blocks.Add((kind == "answer" ? "## Assistant\n\n" : "## Transcription\n\n") + body);
                    }
                if (!includedAnswer && text.Length > 0) blocks.Add("## Assistant\n\n" + text);
            }
            else if (text.Length > 0) blocks.Add("## Error\n\n" + text);
        }
        return string.Join("\n\n", blocks);
    }

    public string ShareConversation(string conversationId, string? assistantMessageId = null)
    {
        var graph = Store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
        var path = SelectedMessages(graph);
        if (graph.Runs.Any(run => run.IsLive)) throw new InvalidOperationException("Wait for generation to finish before sharing.");
        string? run = assistantMessageId is null ? null : path.SingleOrDefault(row => row.Id == assistantMessageId && row.Role == StoredMessageRole.Model)?.RunId
            ?? throw new InvalidOperationException("Assistant message is no longer selected.");
        var rows = graph.Messages.Where(row => run is null ? path.Any(selected => selected.Id == row.Id) || path.Any(selected => selected.Role == StoredMessageRole.Model && selected.RunId == row.RunId) : row.RunId == run)
            .OrderBy(row => graph.Runs.First(value => value.Id == row.RunId).StartedAt).ThenBy(row => row.RunSequence).ThenBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal);
        string text = FormatShareText(graph.Conversation.Title, rows);
        if (text.Length == 0) throw new InvalidOperationException("Selection has no shareable content.");
        return text;
    }
}
