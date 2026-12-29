using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    // Keep delivered metadata exact. Hash the immutable JSON directly, so
    // ordinary watched rows need neither a retained payload nor a second copy.
    private readonly record struct Version(string ConversationId, string? ParentId, string RunId, long Sequence,
        int? ConsumedAtPass, StoredMessageRole Role, StoredMessageStatus Status, long Timestamp,
        string? ModelName, (ulong, ulong, ulong, ulong) Payload)
    {
        internal static Version Of(StoredMessage row)
        {
            Span<ulong> digest = stackalloc ulong[4];
            SHA256.HashData(MemoryMarshal.AsBytes(row.Payload.Json.AsSpan()), MemoryMarshal.AsBytes(digest));
            return new(row.ConversationId, row.ParentId, row.RunId, row.RunSequence, row.ConsumedAtPass,
                row.Role, row.Status, row.Timestamp, row.ModelName, (digest[0], digest[1], digest[2], digest[3]));
        }
    }

    // While a graph is still live, use exact value equality and avoid hashing
    // unchanged payloads. A collected graph must not trigger a duplicate frame.
    private sealed class Publication(StoredMessage initial, StoredMessage? initialSummary)
    {
        private readonly WeakReference<StoredMessage> displayed = new(initial);
        private Version version = Version.Of(initial);
        private StoredMessage? compact = initialSummary;

        internal bool Matches(StoredMessage row, StoredMessage? summary)
        {
            if (compact != summary) return false;
            if (displayed.TryGetTarget(out var previous)) return previous == row;
            if (version != Version.Of(row)) return false;
            displayed.SetTarget(row);
            return true;
        }

        internal void Record(StoredMessage row, StoredMessage? summary)
        {
            version = Version.Of(row);
            displayed.SetTarget(row);
            compact = summary;
        }
    }

    private readonly Dictionary<string, Publication> lastPayloads = [];
    private HashSet<string> watched = [];
    private string? lastStream;
    private JsonObject? sentFrame;

    internal void Watch(JsonElement ids) =>
        watched = ids.EnumerateArray().Select(item => item.GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal);

    // The legacy command carries only an ID. Keep the last delivered version
    // for this Open, independently of the viewport and appearance caches. A
    // digest lets an unwatched row release its text, segments and tool data.
    private readonly Dictionary<string, byte[]> deliveredSummaries = new(StringComparer.Ordinal);

    private static byte[] SummaryVersion(StoredMessage row) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            row.Id, row.ConversationId, row.ParentId, row.RunId, row.RunSequence, row.ConsumedAtPass,
            row.Role, row.Status, row.Timestamp, row.ModelName, row.Payload.Json
        }));

    internal bool MatchesCompact(StoredMessage row) =>
        !deliveredSummaries.TryGetValue(row.Id, out var shown) || shown.AsSpan().SequenceEqual(SummaryVersion(row));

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
            var summary = row.Id.StartsWith("compact_", StringComparison.Ordinal) ? row : null;
            if (lastPayloads.TryGetValue(row.Id, out var prior) && prior.Matches(display, summary)) continue;
            bool delivered = true;
            if (live)
            {
                var frame = JsonSerializer.SerializeToNode(message(display, true), JsonSerializerOptions.Web)!.AsObject();
                if (sentFrame is { } baseFrame && baseFrame["id"]?.GetValue<string>() == row.Id)
                {
                    if (WebJsonPatch.Diff(baseFrame, frame) is { } patch)
                        yield return new { type = "streaming_patch", conversationId, seq, messageId = row.Id, patch };
                    else delivered = false;
                }
                else yield return new { type = "streaming", conversationId, seq, message = frame };
                sentFrame = frame;
            }
            else yield return new { type = "payload", conversationId, seq, message = message(display, false) };
            if (delivered && summary != null) deliveredSummaries[row.Id] = SummaryVersion(row);
            if (prior == null) lastPayloads[row.Id] = new Publication(display, summary);
            else prior.Record(display, summary);
        }
        if (lastStream != null && streaming == null)
        {
            yield return new { type = "streaming", conversationId, seq, message = (object?)null };
            sentFrame = null;
        }
        lastStream = streaming;
    }
}
