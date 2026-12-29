using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// One graph is projected once per refresh, then released. Compact state, the
// path, and visible payloads all refer to the same branch selections.
internal sealed class BrowserMessagePath(DurableGraphSnapshot graph)
{
    internal DurableGraphSnapshot Graph { get; } = graph;
    internal IReadOnlyList<StoredMessage> Selected { get; } = DesktopRuntime.SelectedMessages(graph);
    private StoredMessage[]? visible;
    internal IReadOnlyList<StoredMessage> Visible => visible ??= Selected.Where(DesktopRuntime.IsVisibleMessage).ToArray();
    internal bool Compacting => Selected.Any(row => row.Id.StartsWith("compact_", StringComparison.Ordinal) &&
        Live(row) && Graph.Runs.Any(run => run.IsLive && run.Id == row.RunId));

    internal static bool Live(StoredMessage row) => row.Status is not
        (StoredMessageStatus.Stopped or StoredMessageStatus.Success or StoredMessageStatus.Error);
    internal static string Status(StoredMessage row) =>
        row.Status == StoredMessageStatus.ToolCalling ? "TOOL_CALLING" : row.Status.ToString().ToUpperInvariant();

    private object[]? entries;
    internal object[] Entries() => entries ??= BuildEntries();

    private object[] BuildEntries()
    {
        var siblings = Graph.Messages.Where(row => !row.Id.StartsWith("compact_", StringComparison.Ordinal) && DesktopRuntime.IsVisibleMessage(row))
            .ToLookup(row => (row.ParentId, row.Role));
        var runs = Visible.Where(row => row.Role == StoredMessageRole.Model).ToLookup(row => row.RunId);
        return Visible.Select(row =>
        {
            var anchor = row.Role == StoredMessageRole.Model ? runs[row.RunId].First() : row;
            var branches = siblings[(anchor.ParentId, anchor.Role)]
                .OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
            int index = Array.FindIndex(branches, m => m.Id == anchor.Id);
            bool visible = branches.Length > 1 && index >= 0 && (row.Role == StoredMessageRole.User ||
                row.Role == StoredMessageRole.Model && runs[row.RunId].Last().Id == row.Id);
            return (object)new
            {
                row.Id, row.ParentId, participant = row.Role.ToString().ToUpperInvariant(), status = Status(row),
                showBranchSelector = visible, branchIndex = visible ? index : 0, totalBranches = visible ? branches.Length : 1,
                branchAnchorParentId = visible ? anchor.ParentId : null, branchAnchorMessageId = visible ? anchor.Id : null
            };
        }).ToArray();
    }
}

// Socket actor only. Each Open gets a fresh watch set and patch base.
// Advance the cache only when the caller has sent the yielded frame.
internal sealed class BrowserMessageFeed
{
    private readonly Dictionary<string, (int Hash, StoredMessageStatus State, StoredMessage? Compact)> lastPayloads = [];
    private HashSet<string> watched = [];
    private string? lastStream;
    private JsonObject? sentFrame;

    internal void Watch(JsonElement ids) =>
        watched = ids.EnumerateArray().Select(item => item.GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal);

    // The legacy client supplies only an ID. When a payload has been delivered
    // we can reject a newer same-ID summary even before the next socket refresh.
    internal bool MatchesCompact(StoredMessage row) =>
        !lastPayloads.TryGetValue(row.Id, out var shown) || shown.Compact == row;

    internal void InvalidateAppearance() => lastPayloads.Clear();

    internal IEnumerable<object> Frames(BrowserMessagePath page, long seq, Func<StoredMessage, bool, object> message)
    {
        var conversationId = page.Graph.Conversation.Id;
        foreach (string old in lastPayloads.Keys.Where(id => !watched.Contains(id) && id != lastStream).ToList()) lastPayloads.Remove(old);
        string? streaming = null;
        foreach (var row in page.Visible)
        {
            bool live = BrowserMessagePath.Live(row);
            if (live) streaming = row.Id;
            if (!live && !watched.Contains(row.Id) && row.Id != lastStream) continue;
            var display = DesktopRuntime.ResolveDisplayMessage(page.Graph, row);
            var fingerprint = (display.GetHashCode(), row.Status,
                row.Id.StartsWith("compact_", StringComparison.Ordinal) ? row : null);
            if (lastPayloads.TryGetValue(row.Id, out var prior) && prior == fingerprint) continue;
            if (live)
            {
                var frame = JsonSerializer.SerializeToNode(message(display, true), JsonSerializerOptions.Web)!.AsObject();
                if (sentFrame is { } baseFrame && baseFrame["id"]?.GetValue<string>() == row.Id)
                {
                    if (WebJsonPatch.Diff(baseFrame, frame) is { } patch)
                        yield return new { type = "streaming_patch", conversationId, seq, messageId = row.Id, patch };
                }
                else yield return new { type = "streaming", conversationId, seq, message = frame };
                sentFrame = frame;
            }
            else yield return new { type = "payload", conversationId, seq, message = message(display, false) };
            lastPayloads[row.Id] = fingerprint;
        }
        if (lastStream != null && streaming == null)
        {
            yield return new { type = "streaming", conversationId, seq, message = (object?)null };
            sentFrame = null;
        }
        lastStream = streaming;
    }
}
