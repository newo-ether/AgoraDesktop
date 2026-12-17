namespace Agora.Runtime.Sync;

/// <summary>The payload commitment binds immutable message data, including run identity where applicable.</summary>
public sealed record HistoryNode
{
    public string Id { get; }
    public string? ParentId { get; }
    public string PayloadHash { get; }

    public HistoryNode(string id, string? parentId, string payloadHash)
    {
        Id = RequireDigest(id);
        ParentId = parentId is null ? null : RequireDigest(parentId);
        PayloadHash = RequireDigest(payloadHash);
    }

    internal static string RequireDigest(string value)
    {
        if (value is not { Length: 64 } || !value.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("Expected a canonical 32-byte hex value.", nameof(value));
        return value;
    }
}

public sealed record HistoryProjection(
    IReadOnlyList<HistoryNode> Visible,
    IReadOnlyList<HistoryNode> Hidden,
    IReadOnlyList<string> Pending,
    IReadOnlyList<string> Quarantined);

/// <summary>Immutable, authorized history facts for a single conversation incarnation.</summary>
public sealed class HistoryReplica
{
    private readonly HashSet<HistoryNode> _facts;
    private readonly HashSet<string> _removals;

    public string Root { get; }
    public bool Closed { get; }

    public HistoryReplica(
        string root,
        IEnumerable<HistoryNode>? messages = null,
        IEnumerable<string>? removedBranches = null,
        bool closed = false)
    {
        Root = HistoryNode.RequireDigest(root);
        _facts = (messages ?? []).ToHashSet();
        if (_facts.Contains(null!))
            throw new ArgumentException("A history node cannot be null.", nameof(messages));
        _removals = (removedBranches ?? []).Select(HistoryNode.RequireDigest).ToHashSet(StringComparer.Ordinal);
        Closed = closed;
    }

    public HistoryReplica Merge(HistoryReplica other)
    {
        if (Root != other.Root)
            throw new ArgumentException("Cannot combine different conversation incarnations.", nameof(other));
        return new HistoryReplica(Root, _facts.Concat(other._facts),
            _removals.Concat(other._removals), Closed || other.Closed);
    }

    private enum State { Visible, Hidden, Pending, Quarantined }

    public HistoryProjection Project()
    {
        var definitions = new Dictionary<string, HistoryNode>(StringComparer.Ordinal);
        var states = new Dictionary<string, State>(StringComparer.Ordinal);
        foreach (var node in _facts)
        {
            // Exact duplicates already collapsed. A second definition means equivocation.
            if (!definitions.TryAdd(node.Id, node))
                states[node.Id] = State.Quarantined;
        }

        // Follow parent links iteratively. Cache every resolved path, including gaps and cycles.
        var path = new Stack<HistoryNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in definitions.Keys)
        {
            var cursor = start;
            State state;
            while (!states.TryGetValue(cursor, out state))
            {
                if (!definitions.TryGetValue(cursor, out var node))
                {
                    state = State.Pending;
                    break;
                }
                if (!visited.Add(cursor))
                {
                    state = State.Quarantined;
                    break;
                }
                path.Push(node);
                if (node.ParentId is null)
                {
                    state = Closed ? State.Hidden : State.Visible;
                    break;
                }
                cursor = node.ParentId;
            }
            while (path.TryPop(out var node))
            {
                if (state == State.Visible && _removals.Contains(node.Id))
                    state = State.Hidden;
                states.Add(node.Id, state);
            }
        }

        var visible = new List<HistoryNode>();
        var hidden = new List<HistoryNode>();
        var pending = new List<string>();
        var quarantined = new List<string>();
        foreach (var id in definitions.Keys.Order(StringComparer.Ordinal))
        {
            switch (states[id])
            {
                case State.Visible: visible.Add(definitions[id]); break;
                case State.Hidden: hidden.Add(definitions[id]); break;
                case State.Pending: pending.Add(id); break;
                case State.Quarantined: quarantined.Add(id); break;
            }
        }
        return new HistoryProjection(visible, hidden, pending, quarantined);
    }
}
