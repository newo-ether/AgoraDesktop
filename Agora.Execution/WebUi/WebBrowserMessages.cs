using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private readonly Dictionary<string, (int Hash, StoredMessageStatus State)> lastPayloads = [];
    private string? lastStream;
    // The frame this browser holds for the in-flight message; later frames of the same message
    // travel as patches against it (Android WebUiSync.kt sentFrame).
    private JsonObject? sentFrame;
    private static bool IsVisible(StoredMessage row) => DesktopRuntime.IsVisibleMessage(row);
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
            var display = DesktopRuntime.ResolveDisplayMessage(graph, row);
            var fingerprint = (display.Payload.Json.GetHashCode(StringComparison.Ordinal), row.Status);
            if (lastPayloads.TryGetValue(row.Id, out var prior) && prior == fingerprint) continue;
            lastPayloads[row.Id] = fingerprint;
            if (live)
            {
                var frame = JsonSerializer.SerializeToNode(Message(display, true), JsonSerializerOptions.Web)!.AsObject();
                if (sentFrame is { } baseFrame && baseFrame["id"]?.GetValue<string>() == row.Id)
                {
                    if (WebJsonPatch.Diff(baseFrame, frame) is { } patch)
                        await EmitAsync(new { type = "streaming_patch", conversationId, seq, messageId = row.Id, patch });
                }
                else await EmitAsync(new { type = "streaming", conversationId, seq, message = frame });
                sentFrame = frame;
            }
            else await EmitAsync(new { type = "payload", conversationId, seq, message = Message(display, false) });
        }
        if (lastStream != null && streaming == null)
        {
            await EmitAsync(new { type = "streaming", conversationId, seq, message = (object?)null });
            sentFrame = null;
        }
        lastStream = streaming;
    }
    private string Language() => ToolStrings.Language(Text(runtime.Settings.Read().Element, "appLanguage"));
    // Copy and edit consume the original source; rendered bodies live only in presentation.
    private static object RawText(string raw) =>
        new { markdown = raw, math = Array.Empty<object>(), sourceMap = Array.Empty<object>(), citations = Array.Empty<object>() };
    private static int LoadTokens(JsonElement payload, string raw)
    {
        long total = ContextTokenEstimate.CountText(raw);
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("segments", out var segments) &&
            segments.ValueKind == JsonValueKind.Array)
            foreach (var segment in segments.EnumerateArray())
            {
                string type = Text(segment, "type") ?? "";
                if (type is "thought" or "transcription") total += ContextTokenEstimate.CountText(Text(segment, "content") ?? "");
                else if (type is "tool" or "hosted_tool")
                {
                    total += ContextTokenEstimate.CountText(Text(segment, "toolArgs") ?? "");
                    total += ContextTokenEstimate.CountText(Text(segment, "toolResult") ?? "");
                }
            }
        return (int)Math.Clamp(total, 1L, int.MaxValue);
    }
    internal object Message(StoredMessage row, bool isStreaming)
    {
        var value = row.Payload.Element;
        string raw = Text(value, "text") ?? "";
        bool user = row.Role == StoredMessageRole.User;
        var records = user ? [] : CitationSegments.Read(value);
        bool compact = row.Id.StartsWith("compact_", StringComparison.Ordinal);
        return new
        {
            row.Id, row.ParentId, participant = row.Role.ToString().ToUpperInvariant(), status = Status(row), row.Timestamp,
            row.ModelName, modelDisplay = string.IsNullOrEmpty(row.ModelName) ? null : runtime.ReadModelNames().Label(row.ModelName),
            text = RawText(raw),
            presentation = user ? null : Presentation(row, raw, records, isStreaming), compact,
            // Android WebUiMessagePresentation.kt toWeb: where an automatic user message came from.
            source = SourceProjection(value),
            // Android WebUiMessagePresentation.kt toWeb: the phone's own usage projection, absent
            // when no provider ever reported a figure for this row.
            usage = MessageTokenUsage.FromPayload(value),
            attachments = HistoryAttachments(row), loadTokens = LoadTokens(value, raw)
        };
    }
    // Android WebMessageSource: the kind is already the wire spelling, askUser and the compact
    // Subagent display are omitted when empty, exactly like the phone's serialized frames.
    private static JsonObject? SourceProjection(JsonElement value)
    {
        if (!value.TryGetProperty("source", out var raw) || raw.ValueKind != JsonValueKind.String) return null;
        if (MessageSource.Decode(raw.GetString()) is not { } source) return null;
        var json = new JsonObject { ["kind"] = source.Kind };
        if (source.AskUser is { Count: > 0 } items)
        {
            var array = new JsonArray();
            foreach (var item in items)
            {
                var entry = new JsonObject { ["question"] = item.Question };
                if (item.Answer is not null) entry["answer"] = item.Answer;
                array.Add(entry);
            }
            json["askUser"] = array;
        }
        if (source.SubagentResultDisplay(Text(value, "text") ?? "") is { } snapshot)
        {
            var entry = new JsonObject { ["name"] = snapshot.Name, ["status"] = snapshot.Status };
            if (snapshot.ErrorText is not null) entry["errorText"] = snapshot.ErrorText;
            if (snapshot.ErrorCode is not null) entry["errorCode"] = snapshot.ErrorCode;
            json["subagentResult"] = entry;
        }
        return json;
    }
    // Android WebUiMessagePresentation.kt webPresentation: the phone's own decisions, never a
    // second renderer. Error copy, retry labels and bars all come from the shared presentation.
    private object Presentation(StoredMessage row, string raw, List<CitationRecord> sources, bool isStreaming)
    {
        string language = Language();
        var appearance = runtime.ReadAppearanceOptions();
        var content = MessagePresentation.Content(row, isStreaming, appearance.ToolDisplay, appearance.ThinkingDisplay,
            ToolStrings.Get(language, "failed_to_generate"));
        string answerBody = content.AnswerBodyText ?? "";
        string? retryText = MessagePresentation.RetryText(row, language);
        var activity = MessagePresentation.InlineActivityPresentation(content, false, retryText);
        string sourcesLabel = ToolStrings.Get(language, "citation_sources");
        object blocks = content.UseTimelineSegments
            ? TimelineBlocks(row, isStreaming, content, sources, language) : Array.Empty<object>();
        object? thinkingCard = content.CompactVisible
            ? ThinkingCard(row, isStreaming, content, appearance.ParseInlineDollarMath, language) : null;
        object? answer = !content.UseTimelineSegments && answerBody.Length > 0
            ? WebCitationText(answerBody, sources, isStreaming, appearance.ParseInlineDollarMath, language) : null;
        object? inlineActivity = activity.Mode switch
        {
            AssistantInlineActivityMode.Retry => new { kind = "retry", retryText },
            AssistantInlineActivityMode.Empty => new { kind = "dot", retryText = (string?)null },
            _ => null
        };
        bool compact = row.Id.StartsWith("compact_", StringComparison.Ordinal);
        return new
        {
            useTimeline = content.UseTimelineSegments, useThinkingSheet = content.UseThinkingSheet, blocks, thinkingCard,
            answer,
            inlineTerminalText = content.InlineTerminalText(row, isStreaming, ToolStrings.Get(language, "generation_stopped")),
            terminalFollowsCard = content.TerminalImmediatelyFollowsCard(answerBody),
            errorBarText = content is { ShowsErrorBar: true, ErrorContent: { } error } ? error.ErrorText : null,
            stoppedBar = content.ShowsStoppedBar(row, isStreaming),
            inlineActivity,
            answerTailVisible = MessagePresentation.ShouldShowStreamingTailIndicator(row, isStreaming, false, language),
            compactDetailErrorText = compact ? content.ErrorContent?.ErrorText : null,
            sources = sources.Select(ToWebCitation).ToArray(),
            sourcesTitle = $"{sources.Count} {sourcesLabel}", sourcesLabel,
            copyText = CitationPolicy.CopyText(raw, sources)
        };
    }
    // Android WebUiMessagePresentation.kt toWebCitation: null-safe url and anchor-first excerpt.
    internal static WebCitation ToWebCitation(CitationRecord record) => new(
        record.SourceId, record.Title, CitationPolicy.SafeHttpUrl(record.Url), record.FileName, record.Location,
        record.Excerpt ?? record.AnchorsOrEmpty.FirstOrDefault()?.CitedText);
    // Android WebUiMessagePresentation.kt webCitationText: projected markdown with the phone's
    // citation capsules, remapped source positions and markers.
    private WebTextData WebCitationText(string text, IReadOnlyList<CitationRecord> sources, bool streaming,
        bool parseInlineDollarMath, string language)
    {
        var projection = CitationMarkdownProjectionRules.Project(text, sources, streaming, includeSourcePositions: true);
        if (projection == null) return text.ToWebText(parseInlineDollarMath);
        var mapped = projection.Markdown.ToWebText(parseInlineDollarMath);
        var sourceMap = new List<int[]>();
        int boundary = 0, projectedDelta = 0, previousDelta = 0;
        for (int index = 0; index <= mapped.Markdown.Length; index++)
        {
            while (boundary < mapped.SourceMap.Length && mapped.SourceMap[boundary][0] <= index)
            {
                projectedDelta = mapped.SourceMap[boundary][1] - mapped.SourceMap[boundary][0];
                boundary++;
            }
            int original = index + projectedDelta < projection.SourcePositions.Count
                ? projection.SourcePositions[index + projectedDelta] : text.Length;
            if (original - index != previousDelta)
            {
                sourceMap.Add([index, original]);
                previousDelta = original - index;
            }
        }
        string sourcesLabel = ToolStrings.Get(language, "citation_sources");
        var markers = projection.Markers.Select(marker => new WebCitationMarker(
            marker.Token.ToString(),
            marker.Label,
            marker.Sources.Select(ToWebCitation).ToArray(),
            marker.Sources.Count > 1
                ? $"{marker.Sources.Count} {sourcesLabel}: {marker.Label}"
                : ToolStrings.Get(language, "citation_source_accessibility", marker.Number, marker.Source.Title)
        )).ToArray();
        return mapped with { SourceMap = sourceMap.ToArray(), Citations = markers };
    }
}
