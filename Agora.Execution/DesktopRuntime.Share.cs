using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public string ShareConversation(string conversationId, string? assistantMessageId = null)
    {
        var graph = Store.ReadSnapshot(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
        var path = SelectedMessages(graph);
        if (graph.Runs.Any(run => run.IsLive)) throw new InvalidOperationException("Wait for generation to finish before sharing.");
        string? run = assistantMessageId is null ? null : path.SingleOrDefault(row => row.Id == assistantMessageId && row.Role == StoredMessageRole.Model)?.RunId
            ?? throw new InvalidOperationException("Assistant message is no longer selected.");
        var blocks = new List<string>();
        if (graph.Conversation.Title.Trim() is { Length: > 0 } title) blocks.Add("# " + title);
        foreach (var row in graph.Messages.Where(row => run is null ? path.Any(selected => selected.Id == row.Id) || path.Any(selected => selected.Role == StoredMessageRole.Model && selected.RunId == row.RunId) : row.RunId == run)
            .OrderBy(row => graph.Runs.First(value => value.Id == row.RunId).StartedAt).ThenBy(row => row.RunSequence).ThenBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal))
        {
            if (ProtocolRow(row)) continue;
            var payload = row.Payload.Element;
            string text = MessageText(row).Trim();
            if (row.Role == StoredMessageRole.User)
            {
                var names = new List<string>();
                if (payload.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
                    names.AddRange(attachments.EnumerateArray().Select(item => item.TryGetProperty("fileName", out var name) ? name.GetString() : null).Where(name => !string.IsNullOrWhiteSpace(name))!);
                if (names.Count > 0) text += (text.Length > 0 ? "\n\n" : "") + "Attachments: " + string.Join(", ", names);
                if (payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
                    text += (text.Length > 0 ? "\n" : "") + "Images: " + images.GetArrayLength();
                if (text.Length > 0) blocks.Add("## User\n\n" + text);
            }
            else if (row.Role == StoredMessageRole.Model)
            {
                bool included = false;
                if (payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
                    foreach (var segment in segments.EnumerateArray())
                    {
                        string kind = segment.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "";
                        if (kind is not ("answer" or "transcription") || !segment.TryGetProperty("content", out var content) || content.GetString()?.Trim() is not { Length: > 0 } body) continue;
                        if (kind == "answer") included = true;
                        blocks.Add((kind == "answer" ? "## Assistant\n\n" : "## Transcription\n\n") + body);
                    }
                if (!included && text.Length > 0) blocks.Add("## Assistant\n\n" + text);
            }
            else if (text.Length > 0) blocks.Add("## Error\n\n" + text);
        }
        if (blocks.Count == 0) throw new InvalidOperationException("Selection has no shareable content.");
        return string.Join("\n\n", blocks);
    }
}
