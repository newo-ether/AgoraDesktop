using static Agora.Storage.SyncMessageDetails;
using System.Text;
using System.Text.Json;
using Agora.Runtime.Sync;

namespace Agora.Storage;

internal static class SyncHistoryPolicy
{
    internal static void CheckSyncId(string id)
    {
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected a canonical 32-byte sync identity.");
    }

    private sealed record BodySize(int Bytes);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyncMessage, BodySize> BodySizes = new();

    internal static void ValidateSyncChat(SyncChat chat)
    {
        CheckSyncId(chat.Root);
        if (chat.Runs.Count < 1 || chat.Runs.Count > (chat.Full ? 4096 : 256) ||
            chat.Messages.Count < 1 || chat.Messages.Count > (chat.Full ? 8192 : 512) ||
            !chat.Full && chat.Blobs is { Count: > 0 })
            throw new InvalidDataException("Invalid sync profile or history size.");

        int remaining = chat.Full ? 160 * 1024 * 1024 : 384 * 1024;
        void Count(string text, int limit)
        {
            int size = text is null || text.Length > limit ? limit + 1 : Encoding.UTF8.GetByteCount(text);
            if (size > limit || (remaining -= size) < 0)
                throw new InvalidDataException("History exceeds the sync profile limit.");
        }

        Count(chat.Title, 4096);
        foreach (var member in chat.Members ?? [])
        {
            Count(member.Title, 4096);
            Count(member.Plan, 1_000_000);
        }
        if (chat.Snapshots is { Count: > 0 } snapshots)
        {
            var byId = chat.Messages.ToDictionary(m => m.Id);
            foreach (var (key, raw) in snapshots)
            {
                Count(raw, 1_000_000);
                if (!chat.Full || !byId.TryGetValue(key, out var row)) throw new InvalidDataException();
                var kind = row.Detail == null ? null : ReadDetail(row.Detail)["kind"]?.GetValue<string>();
                if (kind != "compact" && (row.Role != 0 || kind != null)) throw new InvalidDataException();
                try
                {
                    using var json = JsonDocument.Parse(raw);
                    var obj = json.RootElement;
                    if (obj.TryGetProperty("todos", out var list)) SyncPlan.ValidateValue(list.GetRawText(), false);
                    if (obj.TryGetProperty("goal", out var goal)) SyncPlan.ValidateValue(goal.GetRawText(), true);
                    foreach (var field in obj.EnumerateObject())
                        if (field.Name is not ("todos" or "goal" or "clearGoal") ||
                            field.Name == "clearGoal" && field.Value.GetBoolean() && obj.TryGetProperty("goal", out _))
                            throw new InvalidDataException();
                }
                catch (Exception e) when (e is InvalidOperationException or JsonException)
                { throw new InvalidDataException("Invalid frozen Plan.", e); }
            }
        }
        var ids = new HashSet<string>(StringComparer.Ordinal) { chat.Root };
        var runs = new HashSet<string>(StringComparer.Ordinal);
        var messages = new HashSet<(string, long)>();
        const long lastTimestamp = 253402300799999;
        foreach (var run in chat.Runs)
        {
            CheckSyncId(run.Id);
            if (run.ParentId is not null) CheckSyncId(run.ParentId);
            if (!ids.Add(run.Id) || run.Status is < 2 or > 4 || run.StartedAt is < 0 or > lastTimestamp ||
                run.EndedAt is < 0 or > lastTimestamp)
                throw new InvalidDataException("Invalid sync generation.");
            runs.Add(run.Id);
        }
        foreach (var row in chat.Messages)
        {
            CheckSyncId(row.Id);
            if (row.ParentId is not null) CheckSyncId(row.ParentId);
            if (!ids.Add(row.Id) || !runs.Contains(row.RunId) || row.Sequence < 0 ||
                !messages.Add((row.RunId, row.Sequence)) || row.Timestamp is < 0 or > lastTimestamp ||
                row.Role is < 0 or > 2 || row.Status is < 4 or > 6)
                throw new InvalidDataException("Invalid sync message.");
            if (chat.Full && BodySizes.TryGetValue(row, out var knownSize))
            {
                if ((remaining -= knownSize.Bytes) < 0)
                    throw new InvalidDataException("History exceeds the sync profile limit.");
                continue;
            }
            int before = remaining;
            Count(row.Text, remaining);
            if (row.Detail is not null)
            {
                if (!chat.Full) throw new InvalidDataException("Details require an explicit full grant.");
                Count(row.Detail, remaining);
            }
            if (row.Model is not null) Count(row.Model, 4096);
            if (chat.Full) BodySizes.AddOrUpdate(row, new(before - remaining));
        }
        if (!runs.SetEquals(messages.Select(entry => entry.Item1)))
            throw new InvalidDataException("Each shared generation must include its messages.");

        CheckTree(chat.Runs.ToDictionary(r => r.Id, r => r.ParentId));
        CheckTree(chat.Messages.ToDictionary(m => m.Id, m => m.ParentId));
    }

    // Full snapshots must be self-contained. Never load pending, conflicting
    // or cyclic facts into the local graph or guess a missing parent.
    // IDs are already unique. Reachability needs only edges, not another
    // serialization and digest of every payload. Seals are checked at binding.
    private static void CheckTree(Dictionary<string, string?> parents)
    {
        var depth = new Dictionary<string, int>(parents.Count, StringComparer.Ordinal);
        int walk = 0;
        foreach (var start in parents.Keys)
        {
            walk++;
            string? key = start;
            while (key != null)
            {
                if (!depth.TryAdd(key, walk))
                {
                    if (depth[key] == walk) throw new InvalidDataException("Cyclic shared history.");
                    break;
                }
                if (!parents.TryGetValue(key, out key)) throw new InvalidDataException("Incomplete shared history.");
            }
        }
    }
}
