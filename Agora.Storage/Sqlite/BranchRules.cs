
namespace Agora.Storage;

internal static class BranchRules
{
    internal static bool SelectionsEqual(IEnumerable<BranchSelection> left, IEnumerable<BranchSelection> right) =>
        left.OrderBy(s => s.ParentId, StringComparer.Ordinal).ThenBy(s => s.ChildId, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(s => s.ParentId, StringComparer.Ordinal).ThenBy(s => s.ChildId, StringComparer.Ordinal));

    internal static void ValidateParentChain(StoredMessage message, IReadOnlyDictionary<string, StoredMessage> graph) =>
        ValidateParentChain(message, graph, static row => row.ParentId);

    internal static void ValidateParentChain<T>(StoredMessage message, IReadOnlyDictionary<string, T> graph,
        Func<T, string?> parentOf)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { message.Id };
        var parent = message.ParentId;
        while (parent is not null)
        {
            if (!visited.Add(parent) || !graph.TryGetValue(parent, out var ancestor))
                throw new InvalidOperationException("Message parent chain is missing or cyclic.");
            parent = parentOf(ancestor);
        }
    }

    internal static bool HasToolSegments(StoredMessage message) => message.Payload.Element.TryGetProperty("segments", out var segments) &&
        segments.EnumerateArray().Any(segment => segment.TryGetProperty("type", out var type) && type.GetString() == "tool");

    internal static IReadOnlyList<BranchSelection> RepairMessageSelections(IReadOnlyList<BranchSelection> edges,
        IReadOnlyList<StoredMessage> rows, HashSet<string> removed)
    {
        var result = new List<BranchSelection>();
        foreach (var edge in edges)
        {
            if (edge.ParentId is not null && removed.Contains(edge.ParentId)) continue;
            if (!removed.Contains(edge.ChildId)) { result.Add(edge); continue; }
            var old = rows.Single(row => row.Id == edge.ChildId);
            var siblings = rows.Where(row => row.ParentId == old.ParentId && row.Role == old.Role &&
                !row.Id.StartsWith("tool_", StringComparison.Ordinal) && !row.Id.StartsWith("result_", StringComparison.Ordinal) &&
                (row.Role == StoredMessageRole.Model || !HasToolSegments(row)))
                .OrderBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
            int index = Array.FindIndex(siblings, row => row.Id == old.Id);
            var replacement = index < 0 ? null : siblings.Skip(index + 1).FirstOrDefault(row => !removed.Contains(row.Id)) ??
                siblings.Take(index).LastOrDefault(row => !removed.Contains(row.Id));
            if (replacement is not null) result.Add(new(edge.ParentId, replacement.Id));
        }
        return result;
    }
    internal static IReadOnlyList<BranchSelection> RepairRunSelections(IReadOnlyList<BranchSelection> edges,
        IReadOnlyList<StoredRun> rows, HashSet<string> removed)
    {
        var result = new List<BranchSelection>();
        foreach (var edge in edges)
        {
            if (edge.ParentId is not null && removed.Contains(edge.ParentId)) continue;
            if (!removed.Contains(edge.ChildId)) { result.Add(edge); continue; }
            var old = rows.Single(row => row.Id == edge.ChildId);
            var siblings = rows.Where(row => row.ParentRunId == old.ParentRunId).OrderBy(row => row.StartedAt)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
            int index = Array.FindIndex(siblings, row => row.Id == old.Id);
            var replacement = siblings.Skip(index + 1).FirstOrDefault(row => !removed.Contains(row.Id)) ??
                siblings.Take(index).LastOrDefault(row => !removed.Contains(row.Id));
            if (replacement is not null) result.Add(new(edge.ParentId, replacement.Id));
        }
        return result;
    }

    internal static HashSet<string> FindEmptyRuns(IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<StoredRun> runs, HashSet<string> removed)
    {
        var survivingRunIds = messages.Where(row => !removed.Contains(row.Id)).Select(row => row.RunId).ToHashSet(StringComparer.Ordinal);
        var emptyRuns = runs.Where(run => !survivingRunIds.Contains(run.Id))
            .Select(run => run.Id).ToHashSet(StringComparer.Ordinal);
        // An empty ancestor is retained whenever a surviving Run still depends on it.
        bool changed;
        do
        {
            changed = false;
            foreach (var run in runs.Where(run => run.ParentRunId is not null && !emptyRuns.Contains(run.Id)))
                changed |= emptyRuns.Remove(run.ParentRunId!);
        } while (changed);
        return emptyRuns;
    }
}
