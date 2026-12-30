using System.Text.Json;
using Agora.Runtime;

namespace Agora.Storage;

internal static class ToolRoundPolicy
{
    internal static void ValidateToolRound(RunEffectIdentity identity, IReadOnlyList<StoredMessage> messages)
    {
        if (messages.Count < 2 || messages.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != messages.Count ||
            messages.Any(m => m.RunId != identity.RunId || m.ConversationId != identity.ConversationId ||
                m.Status != StoredMessageStatus.Success || m.ConsumedAtPass is not null) || messages[0].Role != StoredMessageRole.Model ||
            messages.Skip(1).Any(m => m.Role != StoredMessageRole.User || m.ParentId != messages[0].Id))
            throw new ArgumentException("Tool round requires one complete assistant call row and its complete results.");
        var calls = ToolSegments(messages[0]).ToArray();
        var ids = calls.Select(CallId).ToArray();
        if (ids.Length == 0 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Tool request IDs must be nonempty and unique.");
        var results = messages.Skip(1).Select(message =>
        {
            var segments = ToolSegments(message).ToArray();
            if (segments.Length != 1 || !segments[0].TryGetProperty("toolResult", out var value) || value.ValueKind == JsonValueKind.Null)
                throw new ArgumentException("Every result row must contain exactly one complete tool result.");
            return CallId(segments[0]);
        }).ToArray();
        if (!ids.Order(StringComparer.Ordinal).SequenceEqual(results.Order(StringComparer.Ordinal)))
            throw new ArgumentException("Tool results must pair exactly with requested IDs.");
    }
    private static IEnumerable<JsonElement> ToolSegments(StoredMessage message)
    {
        if (!message.Payload.Element.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Tool rows require segments protocol metadata.");
        return segments.EnumerateArray().Where(segment => segment.ValueKind == JsonValueKind.Object &&
            segment.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "tool").ToArray();
    }
    private static string CallId(JsonElement segment)
    {
        if (!segment.TryGetProperty("toolCallId", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new ArgumentException("Tool calls/results require an exact call ID.");
        return id.GetString()!;
    }
    internal static StoredMessage WithSequence(StoredMessage message, long sequence) =>
        new(message.Id, message.ConversationId, message.ParentId, message.RunId, sequence, message.Role, message.Status,
            message.Timestamp, message.ModelName, message.ConsumedAtPass, message.Payload);

    internal static IReadOnlyList<StoredMessage>? Replay(IReadOnlyList<StoredMessage> existing,
        IReadOnlyList<StoredMessage> messages)
    {
        var matched = messages.Select(m => existing.SingleOrDefault(row => row.Id == m.Id)).ToArray();
        if (matched.Any(m => m is not null))
        {
            if (matched.Any(m => m is null)) throw new InvalidOperationException("Tool round replay is partial.");
            long start = matched[0]!.RunSequence;
            for (int i = 0; i < messages.Count; i++)
                if (matched[i] != WithSequence(messages[i], checked(start + i)))
                    throw new InvalidOperationException("Tool round replay conflicts with durable rows.");
            return Array.AsReadOnly(matched.Select(m => m!).ToArray());
        }
        return null;
    }
}
