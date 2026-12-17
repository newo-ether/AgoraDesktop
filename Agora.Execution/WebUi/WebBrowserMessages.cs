using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private readonly Dictionary<string, (int Hash, StoredMessageStatus State)> lastPayloads = [];
    private string? lastStream;

    private static IEnumerable<JsonElement> Segments(StoredMessage row) =>
        Value(row.Payload.Element, "segments") is { ValueKind: JsonValueKind.Array } nodes ? nodes.EnumerateArray() : [];
    private static bool IsVisible(StoredMessage row) => row.Role != StoredMessageRole.User ||
        !Segments(row).Any(item => Value(item, "toolResult").ValueKind != JsonValueKind.Undefined);
    private static bool Live(StoredMessage row) => row.Status is not
        (StoredMessageStatus.Stopped or StoredMessageStatus.Success or StoredMessageStatus.Error);
    private static string Status(StoredMessage row) =>
        row.Status == StoredMessageStatus.ToolCalling ? "TOOL_CALLING" : row.Status.ToString().ToUpperInvariant();

    private static object[] PathEntries(DurableGraphSnapshot graph)
    {
        var selected = DesktopRuntime.SelectedMessages(graph).Where(IsVisible).ToArray();
        var siblings = graph.Messages.Where(row => !row.Id.StartsWith("compact_", StringComparison.Ordinal) && IsVisible(row))
            .ToLookup(row => (row.ParentId, row.Role));
        var runs = selected.Where(row => row.Role == StoredMessageRole.Model).ToLookup(row => row.RunId);
        return selected.Select(row =>
        {
            var anchor = row.Role == StoredMessageRole.Model ? runs[row.RunId].First() : row;
            var branches = siblings[(anchor.ParentId, anchor.Role)].OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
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

    private async Task BodiesAsync(DurableGraphSnapshot graph)
    {
        foreach (string old in lastPayloads.Keys.Where(id => !watched.Contains(id) && id != lastStream).ToList()) lastPayloads.Remove(old);
        string? streaming = null;
        foreach (var row in DesktopRuntime.SelectedMessages(graph).Where(IsVisible))
        {
            bool live = Live(row);
            if (live) streaming = row.Id;
            if (!live && !watched.Contains(row.Id) && row.Id != lastStream) continue;
            var fingerprint = (row.Payload.Json.GetHashCode(StringComparison.Ordinal), row.Status);
            if (lastPayloads.TryGetValue(row.Id, out var prior) && prior == fingerprint) continue;
            lastPayloads[row.Id] = fingerprint;
            await EmitAsync(new { type = live ? "streaming" : "payload", conversationId, seq, message = Message(row) });
        }
        if (lastStream != null && streaming == null)
            await EmitAsync(new { type = "streaming", conversationId, seq, message = (object?)null });
        lastStream = streaming;
    }

    private object Message(StoredMessage row)
    {
        var value = row.Payload.Element;
        string raw = Text(value, "text") ?? "";
        bool user = row.Role == StoredMessageRole.User;
        var sources = user ? [] : AnswerCitations.Read(value);
        var text = WebText(raw, sources);
        var items = Details(row)
            .Select((item, index) =>
            {
                bool tool = Text(item, "type") is "tool" or "hosted_tool";
                var call = Value(item, "toolCall");
                string title = tool ? Text(item, "toolDisplayName") ?? Text(item, "toolName") ?? Text(call, "name") ?? "Tool" : "Thinking";
                string content = Text(item, "toolResult") ?? Text(item, "content") ?? Text(call, "arguments") ?? "";
                return new { detailIndex = index, type = tool ? "tool" : "thinking", title, summary = title,
                    content = WebText(content, []), streaming = Live(row), toolState = Text(item, "toolState"), toolDetail = tool ? ToolDetail(item, content) : null };
            }).ToArray();
        var presentation = user ? null : new
        {
            useTimeline = false, useThinkingSheet = runtime.ReadAppearanceOptions().ThinkingDisplay == "bottom_sheet",
            blocks = Array.Empty<object>(),
            thinkingCard = items.Length == 0 ? null : new
            {
                key = row.Id, title = "Thinking", liveBaseMs = Live(row) ? row.Timestamp : (long?)null, icon = "thinking",
                autoExpansionActive = Live(row), precededByAnswer = false, imageDetailIndex = (int?)null, items
            },
            answer = text, inlineTerminalText = (string?)null, terminalFollowsCard = false,
            errorBarText = row.Status == StoredMessageStatus.Error ? Text(value, "error") ?? "Generation failed" : null,
            stoppedBar = row.Status == StoredMessageStatus.Stopped, answerTailVisible = Live(row),
            inlineActivity = Live(row) && raw.Length == 0 ? new { kind = "thinking" } : null,
            sources = sources.Select((source, index) => new { id = (index + 1).ToString(), source.Title, url = source.Url.AbsoluteUri }),
            sourcesTitle = "Sources", sourcesLabel = "Sources", copyText = AnswerCitations.Copy(value)
        };
        return new
        {
            row.Id, row.ParentId, participant = row.Role.ToString().ToUpperInvariant(), status = Status(row), row.Timestamp,
            row.ModelName, modelDisplay = row.ModelName, text, presentation, compact = row.Id.StartsWith("compact_", StringComparison.Ordinal),
            attachments = HistoryAttachments(row), loadTokens = (raw.Length + 3) / 4
        };
    }

    // Shield fenced/inline code before replacing TeX. The WebUI renderer uses an
    // indexed placeholder and source offsets so search highlights survive math.
    private static readonly Regex MathAndCode = new(
        @"\x60{3}[\s\S]*?(?:\x60{3}|$)|\x60[^\x60\n]*\x60|\\\[[\s\S]*?\\\]|\\\([\s\S]*?\\\)|\$\$[\s\S]*?\$\$|\$(?![\s$])[^$\n]+?(?<![\\\s])\$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private object WebText(string raw, AnswerSource[] sources)
    {
        var math = new List<object>();
        var sourceMap = new List<int[]>();
        var citations = new List<object>();
        var body = new StringBuilder();
        var positions = sources.SelectMany((source, i) => source.Anchors.Select(a => (a.EndIndex, source, i)))
            .Where(entry => entry.EndIndex > 0 && entry.EndIndex <= raw.Length).ToLookup(entry => entry.EndIndex);
        foreach (var batch in positions.OrderByDescending(group => group.Key))
        {
            string marker = "\uE002" + citations.Count + "\uE003";
            citations.Add(new { token = marker, label = batch.First().source.Label,
                sources = batch.Select(entry => new { id = (entry.i + 1).ToString(), entry.source.Title, url = entry.source.Url.AbsoluteUri }) });
            body.Append(raw.AsSpan(0, batch.Key));
            body.Append(marker);
            raw = body.ToString() + raw[batch.Key..];
            body.Clear();
        }
        int from = 0;
        bool single = runtime.ReadAppearanceOptions().ParseInlineDollarMath;
        try
        {
            foreach (Match match in MathAndCode.Matches(raw))
            {
                string part = match.Value;
                if (part[0] == '\x60' || match.Index > 0 && raw[match.Index - 1] == '\\') continue;
                int size = part.StartsWith('$') && !part.StartsWith("$$", StringComparison.Ordinal) ? 1 : 2;
                if (size == 1 && !single || math.Count >= 512) continue;
                body.Append(raw.AsSpan(from, match.Index - from)).Append('\uE000').Append(math.Count).Append('\uE001');
                math.Add(new { tex = part[size..^size], display = part.StartsWith("$$") || part.StartsWith(@"\[") });
                from = match.Index + match.Length;
                sourceMap.Add([body.Length, from]);
            }
        }
        catch (RegexMatchTimeoutException) { }
        return new { markdown = body.Append(raw.AsSpan(from)).ToString(), math, sourceMap, citations };
    }
}
