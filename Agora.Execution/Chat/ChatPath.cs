using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using static Agora.Execution.DisplayMessages;

namespace Agora.Execution;

// All readers of one frame share one traversal. Keep protocol rows in Selected
// for media and tool references, and only present Visible rows in the timeline.
public sealed class ChatPath
{
    public DurableGraphSnapshot Graph { get; }
    public IReadOnlyList<StoredMessage> Selected { get; }
    public IReadOnlyList<StoredMessage> Visible { get; }
    private readonly Lazy<ILookup<(string?, StoredMessageRole), StoredMessage>> siblings;
    private readonly Lazy<Dictionary<string, int>> positions;

    public ChatPath(DurableGraphSnapshot graph) : this(graph, SelectBranch(graph)) { }

    private ChatPath(DurableGraphSnapshot graph, IReadOnlyList<StoredMessage> selected)
    {
        Graph = graph;
        Selected = selected;
        Visible = Array.AsReadOnly(Selected.Where(IsVisibleMessage).ToArray());
        siblings = new(() => graph.Messages.ToLookup(message => (message.ParentId, message.Role)));
        positions = new(() => Visible.Select((row, index) => (row.Id, index))
            .ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal));
    }

    internal static IReadOnlyList<StoredMessage> SelectBranch(DurableGraphSnapshot graph)
    {
        var byId = new Dictionary<string, StoredMessage>(graph.Messages.Count, StringComparer.Ordinal);
        var childrenByParent = new Dictionary<string, List<StoredMessage>>(graph.Messages.Count, StringComparer.Ordinal);
        foreach (var row in graph.Messages)
        {
            byId[row.Id] = row;
            string key = row.ParentId ?? "";
            if (!childrenByParent.TryGetValue(key, out var siblings)) childrenByParent[key] = siblings = [];
            siblings.Add(row);
        }
        var branchBearing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in graph.Messages)
        {
            if (!IsVisibleMessage(row)) continue;
            string? cursor = row.Id;
            while (cursor is not null && branchBearing.Add(cursor))
                cursor = byId.TryGetValue(cursor, out var current) ? current.ParentId : null;
        }
        var selectionsByParent = new Dictionary<string, BranchSelection>(StringComparer.Ordinal);
        foreach (var selection in graph.MessageSelections)
        {
            string key = selection.ParentId ?? "";
            if (!selectionsByParent.TryAdd(key, selection))
                throw new InvalidOperationException("Sequence contains more than one matching element.");
        }
        var result = new List<StoredMessage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string parent = "";
        while (true)
        {
            if (!childrenByParent.TryGetValue(parent, out var children) || children.Count == 0) break;
            var candidates = children.Where(m => branchBearing.Contains(m.Id)).ToArray();
            if (candidates.Length == 0) break;
            selectionsByParent.TryGetValue(parent, out var selection);
            StoredMessage child;
            if (selection is null)
                child = candidates.OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).First();
            else
            {
                var matched = children.SingleOrDefault(m => m.Id == selection.ChildId)
                    ?? throw new InvalidDataException("Selected message edge is missing.");
                child = branchBearing.Contains(matched.Id) ? matched
                    : candidates.OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).First();
            }
            if (!seen.Add(child.Id)) throw new InvalidDataException("Selected message path is cyclic.");
            result.Add(child);
            parent = child.Id;
        }
        return result.AsReadOnly();
    }

    // Version the selected graph, not the page a particular reader has loaded.
    // A branch command must not affect descendants added after its confirmation.
    internal static string GraphRevision(DurableGraphSnapshot graph)
    {
        var chat = graph.Conversation;
        // A parent's automatic acknowledgement advances the child storage clock even
        // after an idle page was published. Version the child's actual content instead.
        JsonObject? agent = null;
        if (SqliteConversationStore.AgentParent(chat) != null)
        {
            agent = JsonNode.Parse(chat.Payload.Json)!.AsObject();
            agent.Remove("subagentDeliveredResultId");
        }
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            chat.Id, chat.ModelId, chat.Title, chat.LastUpdated, agent,
            changed = agent == null ? chat.DataChangedAt : (long?)null,
            messages = graph.Messages.Select(m => new
            {
                m.Id, m.ParentId, m.RunId, m.RunSequence, m.Role, m.Status, m.Timestamp, m.ModelName,
                body = agent == null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(m.Payload.Json))
            }),
            graph.MessageSelections, graph.RunSelections
        })));
    }

    internal static void CheckRevision(DurableGraphSnapshot? graph, string? revision)
    {
        if (revision != null && (graph == null || graph.Runs.Any(run => run.IsLive) || GraphRevision(graph) != revision))
            throw new InvalidOperationException("The conversation changed.");
    }

    internal static List<StoredMessage> Ancestors(DurableGraphSnapshot graph, string id)
    {
        var rows = graph.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var result = new List<StoredMessage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = id;
        while (next is not null)
        {
            if (!seen.Add(next) || !rows.TryGetValue(next, out var row)) throw new InvalidDataException("Context ancestry is invalid.");
            result.Add(row);
            next = row.ParentId;
        }
        result.Reverse();
        return result;
    }

    internal static bool IsNormalMessage(StoredMessage message) => !message.Id.StartsWith("compact_", StringComparison.Ordinal) &&
        (!message.Payload.Element.TryGetProperty("segments", out var segments) || segments.EnumerateArray().All(segment =>
            !segment.TryGetProperty("type", out var type) || type.GetString() != "tool"));
    internal static string MessageText(StoredMessage message) => message.Payload.Element.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "";

    public IReadOnlyList<StoredMessage> Siblings(StoredMessage target) =>
        OrderBranches(siblings.Value[(target.ParentId, target.Role)]);

    internal static IReadOnlyList<StoredMessage> MessageBranches(DurableGraphSnapshot graph, StoredMessage target) =>
        OrderBranches(graph.Messages.Where(row => row.ParentId == target.ParentId && row.Role == target.Role));

    private static StoredMessage[] OrderBranches(IEnumerable<StoredMessage> rows) =>
        rows.Where(row => IsVisibleMessage(row) && (row.Role == StoredMessageRole.Model || IsNormalMessage(row)) &&
            !row.Id.StartsWith("compact_", StringComparison.Ordinal))
            .OrderBy(row => row.Timestamp).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

    internal static StoredMessage? MessageActionAnchor(DurableGraphSnapshot graph, StoredMessage target) =>
        MessageActionAnchor(SelectBranch(graph).Where(IsVisibleMessage).ToArray(), target);

    internal static StoredMessage? MessageActionAnchor(IReadOnlyList<StoredMessage> selected, StoredMessage target, int index = 0)
    {
        if (target.Id.StartsWith("compact_", StringComparison.Ordinal) || !IsVisibleMessage(target) ||
            (!IsNormalMessage(target) && !HasRoundReferences(target))) return null;
        if (target.Role == StoredMessageRole.User) return target;
        while (index < selected.Count && selected[index].Id != target.Id) index++;
        if (index >= selected.Count) return null;
        for (int i = index + 1; i < selected.Count && selected[i].RunId == target.RunId; i++)
            if (selected[i].Role == StoredMessageRole.Model && (IsNormalMessage(selected[i]) || HasRoundReferences(selected[i])))
                return null;
        StoredMessage? first = null;
        for (int i = index; i >= 0 && selected[i].RunId == target.RunId; i--)
            if (selected[i].Role == StoredMessageRole.Model) first = selected[i];
        return first;
    }

    public static bool BranchDeletesConversation(DurableGraphSnapshot graph, string rootId) =>
        graph.Messages.Count != 0 && MessageSubtree.Members(graph.Messages, rootId).Count == graph.Messages.Count;

    public StoredMessage? ActionAnchor(StoredMessage row) =>
        positions.Value.TryGetValue(row.Id, out int index) && Visible[index] == row
            ? MessageActionAnchor(Visible, row, index) : null;

    public ChatPath? Patch(StreamingCheckpointUpdate update, out StoredMessage? applied)
    {
        applied = null;
        if (Graph.Conversation.Id != update.ConversationId) return null;
        for (int i = 0; i < Graph.Messages.Count; i++)
        {
            var row = Graph.Messages[i];
            if (row.Id != update.MessageId) continue;
            applied = update.ApplyTo(row);
            if (applied == null) return null;
            var messages = Graph.Messages.ToArray();
            messages[i] = applied;
            var graph = new DurableGraphSnapshot(Graph.Conversation, Graph.Runs, messages,
                Graph.MessageSelections, Graph.RunSelections);
            // Checkpoint patches keep all graph identities and edges. Only a
            // visibility change can alter which child carries the selected path.
            if (IsVisibleMessage(row) != IsVisibleMessage(applied)) return new(graph);
            var selected = Selected.ToArray();
            int at = Array.FindIndex(selected, candidate => candidate.Id == row.Id);
            if (at >= 0) selected[at] = applied;
            return new(graph, Array.AsReadOnly(selected));
        }
        return null;
    }

    private static bool IsRealUserRow(StoredMessage row) =>
        row.Role == StoredMessageRole.User && IsVisibleMessage(row) &&
        !row.Id.StartsWith("compact_", StringComparison.Ordinal);

    // Compose deleteSettlementTargetMessageId: deleting one USER edit branch stays at that
    // level when a sibling survives; everything else falls back to the nearest real USER
    // ancestor, then to the first real USER on the remaining selected path.
    public string? DeleteSettlementTarget(DurableGraphSnapshot before, StoredMessage deletedRoot)
    {
        var remainingPath = Visible;
        if (IsRealUserRow(deletedRoot) &&
            remainingPath.FirstOrDefault(row => IsRealUserRow(row) && row.ParentId == deletedRoot.ParentId) is { } sibling)
            return sibling.Id;
        string? ancestor = NearestRealUserAncestor(before, deletedRoot.Id);
        if (ancestor is not null && remainingPath.Any(row => row.Id == ancestor)) return ancestor;
        return remainingPath.FirstOrDefault(IsRealUserRow)?.Id;
    }

    private static string? NearestRealUserAncestor(DurableGraphSnapshot graph, string messageId)
    {
        var byId = new Dictionary<string, StoredMessage>(StringComparer.Ordinal);
        foreach (var row in graph.Messages) byId[row.Id] = row;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? parentId = byId.TryGetValue(messageId, out var self) ? self.ParentId : null;
        while (parentId is not null && visited.Add(parentId))
        {
            if (!byId.TryGetValue(parentId, out var parent)) return null;
            if (IsRealUserRow(parent)) return parent.Id;
            parentId = parent.ParentId;
        }
        return null;
    }
}
