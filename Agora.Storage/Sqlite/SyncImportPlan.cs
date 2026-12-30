using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime.Sync;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncTraceCompatibility;
using static Agora.Storage.SyncHistoryPolicy;

namespace Agora.Storage;

// Scoped to one import transaction. It compares immutable rows before the store
// assigns local IDs. Only the owner can resolve media and persist the result.
internal sealed class SyncImportPlan
{
    // Wire strings in cached local Runs are immutable. Reuse the validation of
    // their exact bytes, but recheck every external link against this incoming graph.
    private sealed record CheckedDetail(string? Kind, string[] Calls);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, CheckedDetail> CheckedDetails = new();

    private readonly Dictionary<string, CheckedDetail> reused = [];
    private readonly Dictionary<string, JsonObject> details = [];
    private readonly IReadOnlySet<string> hidden;
    private readonly bool allowPendingMedia;
    internal SyncChat Chat { get; }
    internal SyncChat? Existing { get; }
    internal IReadOnlyDictionary<string, SyncRun> OldRuns { get; }
    internal IReadOnlyDictionary<string, SyncMessage> OldRows { get; }
    internal IReadOnlyDictionary<string, SyncMessage> Upgrades { get; }
    internal SyncRun[] NewRuns { get; }
    internal SyncMessage[] NewRows { get; }
    internal IReadOnlyDictionary<string, SyncMessage> Enriched { get; }
    internal IReadOnlyDictionary<string, SyncMessage> Messages { get; }

    internal SyncImportPlan(SyncChat chat, SyncChat? existing, IReadOnlySet<string> hidden, bool allowPendingMedia)
    {
        Chat = chat;
        Existing = existing;
        this.hidden = hidden;
        this.allowPendingMedia = allowPendingMedia;
        OldRuns = existing?.Runs.ToDictionary(r => r.Id) ?? new Dictionary<string, SyncRun>();
        OldRows = existing?.Messages.ToDictionary(m => m.Id) ?? new Dictionary<string, SyncMessage>();
        var upgrades = new Dictionary<string, SyncMessage>();
        Upgrades = upgrades;
        foreach (var row in chat.Messages)
        {
            if (row.Detail == null) continue;
            if (allowPendingMedia && OldRows.GetValueOrDefault(row.Id) == row &&
                CheckedDetails.TryGetValue(row.Detail, out var validated))
                reused.Add(row.Id, validated);
            else details.Add(row.Id, ReadDetail(row.Detail));
        }
        var calls = chat.Messages.Where(m => m.ParentId != null && Kind(m.Id) == "result")
            .Select(m => (m.ParentId, m.RunId)).ToHashSet();
        foreach (var run in chat.Runs)
            if (OldRuns.TryGetValue(run.Id, out var previous) && run != previous)
                throw new InvalidDataException("A shared generation changed.");
        foreach (var row in chat.Messages)
        {
            if (hidden.Contains(row.Id) && !OldRows.ContainsKey(row.Id)) continue;
            if (OldRows.TryGetValue(row.Id, out var previous))
            {
                if (row == previous || (row.Detail == null || previous.Detail == null) &&
                    (row with { Detail = null }) == (previous with { Detail = null })) continue;
                bool call = calls.Contains((row.Id, row.RunId));
                if (allowPendingMedia && CanEnrichTrace(previous, row, call))
                {
                    upgrades.Add(row.Id, row);
                    continue;
                }
                if (allowPendingMedia && CanEnrichTrace(row, previous, call)) continue;
            }
            else if (!OldRuns.ContainsKey(row.RunId)) continue;
            throw new InvalidDataException("A shared message conflicts with immutable history.");
        }
        NewRuns = chat.Runs.Where(r => !hidden.Contains(r.Id) && !OldRuns.ContainsKey(r.Id)).ToArray();
        NewRows = chat.Messages.Where(m => !hidden.Contains(m.Id) && !OldRows.ContainsKey(m.Id)).ToArray();
        var enriched = chat.Messages.Where(row => !hidden.Contains(row.Id) && row.Detail != null
            && OldRows.TryGetValue(row.Id, out var old) && old.Detail == null).ToDictionary(m => m.Id);
        foreach (var (key, row) in Upgrades) enriched[key] = row;
        Enriched = enriched;
        if (existing is not null)
            ValidateSyncChat(new(chat.Root, existing.Title, existing.Runs.Concat(NewRuns).ToArray(),
                existing.Messages.Select(m => Enriched.GetValueOrDefault(m.Id) ?? m).Concat(NewRows).ToArray(), existing.Full));
        Messages = chat.Messages.ToDictionary(row => row.Id);
    }

    private string? Kind(string key)
    {
        if (reused.TryGetValue(key, out var hit)) return hit.Kind;
        if (details.GetValueOrDefault(key)?["kind"] is not { } node) return null;
        return node is JsonValue value && value.TryGetValue<string>(out var kind)
            ? kind : throw new InvalidDataException("Invalid message kind.");
    }

    internal Dictionary<string, JsonObject> Project(Dictionary<string, string> local, Func<string, bool, string> resolveFile)
    {
        foreach (var row in NewRows)
            if (details.TryGetValue(row.Id, out var detail))
                local[row.Id] = SyncRowPrefix(row, detail) + local[row.Id];
        foreach (var (key, validated) in reused)
            foreach (var call in validated.Calls)
                if (!Messages.TryGetValue(call, out var targetRow) || targetRow.RunId != Messages[key].RunId ||
                    !hidden.Contains(key) && hidden.Contains(call))
                    throw new InvalidDataException("Invalid message detail.");
        var mapped = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (key, detail) in details)
        {
            var row = Messages[key];
            bool ignored = hidden.Contains(key);
            string? Round(string remote) => Messages.TryGetValue(remote, out var target) && target.RunId == row.RunId
                ? ignored ? remote : hidden.Contains(remote) ? null : local[remote] : null;
            try
            {
                if (Enriched.ContainsKey(key) && !local[key].StartsWith(SyncRowPrefix(row, detail), StringComparison.Ordinal))
                    throw new InvalidDataException("Shared message kind changed.");
                bool importing = !ignored && (!OldRows.ContainsKey(key) || Enriched.ContainsKey(key));
                var links = new List<string>();
                bool hasFiles = false;
                var body = ImportDetail(detail, remote =>
                {
                    links.Add(remote);
                    return Round(remote);
                }, path =>
                {
                    hasFiles = true;
                    return resolveFile(path, importing);
                }, allowPendingMedia);
                if (allowPendingMedia && !hasFiles)
                    CheckedDetails.AddOrUpdate(row.Detail!, new(Kind(key), links.ToArray()));
                if (!ignored) mapped.Add(key, body);
            }
            catch (Exception error) when (error is InvalidOperationException or JsonException or FormatException)
            {
                throw new InvalidDataException("Invalid message detail.", error);
            }
        }
        return mapped;
    }

    // Only fill gaps. Existing explicit or implicit choices win over imported siblings.
    internal IEnumerable<(SelectionKind Kind, IEnumerable<BranchSelection> Old, IEnumerable<BranchSelection> Incoming)>
        SelectBranches(IReadOnlyDictionary<string, string> local)
    {
        string? Parent(string? parent) => parent is null ? null : local[parent];
        yield return (SelectionKind.Run,
            OldRuns.Values.OrderBy(r => r.StartedAt).ThenBy(r => local[r.Id], StringComparer.Ordinal)
                .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])),
            NewRuns.OrderBy(r => r.Id, StringComparer.Ordinal)
                .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])));
        // Parallel results can be siblings, and protocol side-chains attach below visible answers.
        // Only write default selections along paths that reach a visible message, preferring
        // the branch that continues to a visible descendant.
        var allRows = OldRows.Values.Concat(NewRows).ToDictionary(row => row.Id, StringComparer.Ordinal);
        bool IsSyncProtocol(SyncMessage row) =>
            Kind(row.Id) is "tool" or "result" ||
            local[row.Id].StartsWith("tool_", StringComparison.Ordinal) ||
            local[row.Id].StartsWith("result_", StringComparison.Ordinal);
        var branchBearing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in allRows.Values)
        {
            if (IsSyncProtocol(row)) continue;
            string? cursor = row.Id;
            while (cursor is not null && branchBearing.Add(cursor))
                cursor = allRows.TryGetValue(cursor, out var current) ? current.ParentId : null;
        }
        var continued = NewRows.Select(row => row.ParentId).ToHashSet();
        yield return (SelectionKind.Message,
            OldRows.Values.Where(m => branchBearing.Contains(m.Id))
                .OrderBy(m => m.Timestamp).ThenBy(m => local[m.Id], StringComparer.Ordinal)
                .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])),
            NewRows.Where(m => branchBearing.Contains(m.Id))
                .OrderBy(m => !continued.Contains(m.Id) && Kind(m.Id) == "result")
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])));
    }
}
