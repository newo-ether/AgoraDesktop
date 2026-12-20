using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

/// <summary>Only the admitted spoken turn may feed the live speech engine.</summary>
public sealed class VoiceReplyReader(string runId)
{
    private readonly Dictionary<string, int> consumed = new(StringComparer.Ordinal);
    public string RunId => runId;
    public bool HasText { get; private set; }

    public IReadOnlyList<string> Update(StoredMessage row)
    {
        if (row.RunId != RunId || row.Role != StoredMessageRole.Model || !DesktopRuntime.IsVisibleMessage(row)) return [];
        int start = consumed.GetValueOrDefault(row.Id);
        if (start == int.MaxValue) return [];
        if (row.Status is StoredMessageStatus.Error or StoredMessageStatus.Stopped)
        {
            consumed[row.Id] = int.MaxValue;
            return [];
        }
        if (!row.Payload.Element.TryGetProperty("text", out var field) ||
            field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 } raw) return [];
        bool settled = row.Status == StoredMessageStatus.Success;
        var text = VoiceSpeechText.Clean(raw, settled);
        HasText |= VoiceSpeechText.HasSpeech(text);
        var chunks = VoiceSpeechText.Chunks(text, ref start, settled, true);
        consumed[row.Id] = settled ? int.MaxValue : start;
        return chunks;
    }
}
