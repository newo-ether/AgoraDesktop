using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, (StoredMessage Row, WebMessageEntrance Control)> _messageRows = new();
    private readonly HashSet<string> _knownMessageRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entranceSends = new(StringComparer.Ordinal);
    private string? _messageEntranceConversation;
    private bool _loadingConversation;
    private readonly Dictionary<(string Row, int Segment), MarkdownView> _markdownBodies = new();
    private readonly Dictionary<string, StackPanel> _messageActionHosts = new();
    private readonly Dictionary<string, (bool Continuation, bool TurnTail)> _messageRowFlags = new();

    private StackPanel MessageActionHost(StoredMessage row)
    {
        if (!_messageActionHosts.TryGetValue(row.Id, out var host))
        {
            host = new StackPanel { Name = "MessageActionsHost" };
            if (row.Role == StoredMessageRole.Model) host.Children.Add(new WebAssistantActions());
            _messageActionHosts.Add(row.Id, host);
        }
        if (host.Parent is Panel parent) parent.Children.Remove(host);
        UpdateMessageActions(host, row);
        return host;
    }

    private void UpdateMessageActions(StackPanel host, StoredMessage row)
    {
        if (row.Role == StoredMessageRole.Model)
        {
            bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            ((WebAssistantActions)host.Children[0]).Update(live ? null : AnswerActions(row), !live,
                live && AnswerTailVisible(row), ReducedMotion);
            host.IsVisible = row.Status != StoredMessageStatus.Error;
        }
        else
        {
            host.Children.Clear();
            if (MessageActions(row) is { } actions) host.Children.Add(actions);
        }
    }

    // Mirrors Compose streamingTailPresentation: the tail dot belongs to the row only while its
    // last visible segment is an answer. Tool calls, thinking, retries and status detail take the
    // tail away so the inline activity owns the moment instead.
    private bool AnswerTailVisible(StoredMessage row)
    {
        var payload = row.Payload.Element;
        if (payload.TryGetProperty("statusDetail", out _)) return false;
        if (payload.TryGetProperty("retryAttempt", out var retry) && retry.TryGetInt32(out int attempt) && attempt > 0) return false;
        var blocks = AssistantBlocks(row);
        var last = blocks.LastOrDefault(block => ToolCards.IsVisibleAnswer(block) || ToolCards.IsDetail(block));
        return last.ValueKind != JsonValueKind.Undefined
            ? ToolCards.IsVisibleAnswer(last)
            : !string.IsNullOrWhiteSpace(StringValue(payload, "text"));
    }

    private MarkdownView AnswerMarkdown(StoredMessage row, string answer, int segment, bool streaming, int sourceOffset = 0)
    {
        var key = (row.Id, segment);
        if (!_markdownBodies.TryGetValue(key, out var view))
        {
            _markdownBodies.Add(key, view = new MarkdownView());
            view.Rendered += PaintThreadSearch;
        }
        if (view.Parent is Panel parent) parent.Children.Remove(view);
        bool active = row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error or StoredMessageStatus.Stopped);
        view.SetCitations(row.Payload.Json.Contains("citation", StringComparison.Ordinal)
            ? AnswerCitations.Read(row.Payload.Element) : [], sourceOffset, OpenSources,
            active && row.Payload.Json.Contains("deepSeekEndpoint", StringComparison.Ordinal));
        view.Update(answer, streaming);
        return view;
    }

    // An answer delta must leave the live text, math, and thinking cards in the
    // visual tree. Rebuild only when the structure before the answer changes.
    private static bool UpdateAnswerTail(WebMessageEntrance entrance, StoredMessage previous, StoredMessage row)
    {
        if (row.Role != StoredMessageRole.Model || row.Status is StoredMessageStatus.Stopped or StoredMessageStatus.Error ||
            previous.Status is not (StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling) ||
            entrance.Child is not StackPanel panel || panel.Children.Count < 2 ||
            panel.Children[^2] is not MarkdownView view || panel.Children[^1].Name != "MessageActionsHost") return false;

        var payload = row.Payload.Element;
        var old = previous.Payload.Element;
        if (row.Status == StoredMessageStatus.Success && payload.TryGetProperty("deepSeekEndpoint", out _) ||
            payload.TryGetProperty("statusDetail", out _) ||
            payload.TryGetProperty("retryAttempt", out var retry) && retry.TryGetInt32(out int count) && count > 0 ||
            !payload.TryGetProperty("segments", out var blocks) || blocks.ValueKind != JsonValueKind.Array ||
            !old.TryGetProperty("segments", out var prior) || prior.ValueKind != JsonValueKind.Array ||
            blocks.GetArrayLength() != prior.GetArrayLength() || blocks.GetArrayLength() == 0) return false;
        int last = blocks.GetArrayLength() - 1;
        if (StringValue(blocks[last], "type") != "answer" || StringValue(prior[last], "type") != "answer") return false;
        for (int i = 0; i < last; i++)
            if (!JsonElement.DeepEquals(prior[i], blocks[i])) return false;
        string answer = StringValue(blocks[last], "content");
        string before = StringValue(prior[last], "content");
        if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(answer) ||
            !view.Source.EndsWith(before, StringComparison.Ordinal)) return false;
        // Compact mode merges earlier answer segments in the same presenter.
        view.Update(view.Source[..^before.Length] + answer, row.Status != StoredMessageStatus.Success);
        return true;
    }

    private void ReconcileMessageRows()
    {
        if (_messageEntranceConversation != _conversationId)
        {
            _messageEntranceConversation = _conversationId;
            _knownMessageRows.Clear();
        }
        var pathRows = _graph is null ? [] : DesktopRuntime.SelectedMessages(_graph).Where(DesktopRuntime.IsVisibleMessage).ToArray();
        RefreshCompactDetails(pathRows);
        RefreshSegmentDetails(pathRows);
        var rows = SelectMessagePage(pathRows).ToArray();
        var pageAnchor = BeginPagePresentation(rows);
        if (_branchVisual is { TargetRun: { } targetRun, UserVisual: { } sourceUser } branch)
        {
            var replacement = rows.FirstOrDefault(row => row.Role == StoredMessageRole.User && row.RunId == targetRun);
            if (replacement is not null)
            {
                branch.TargetUser = replacement.Id;
                if (!_messageRows.TryGetValue(replacement.Id, out var transferred) || !ReferenceEquals(transferred.Control, sourceUser.Control))
                {
                    _messageRows.Remove(sourceUser.Row.Id);
                    _messageRows[replacement.Id] = sourceUser;
                    sourceUser.Control.Tag = replacement.Id;
                    _knownMessageRows.Add(replacement.Id);
                }
            }
        }
        var liveIds = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _messageRows.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _messageRows.Remove(stale);
        foreach (var stale in _markdownBodies.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _markdownBodies.Remove(stale);
        foreach (var stale in _messageActionHosts.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _messageActionHosts.Remove(stale);
        foreach (var stale in _messageRowFlags.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _messageRowFlags.Remove(stale);
        foreach (var stale in _retryActivities.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _retryActivities.Remove(stale);
        foreach (var stale in _infoGroups.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoGroups.Remove(stale);
        foreach (var stale in _infoCards.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoCards.Remove(stale);
        foreach (var stale in _infoItems.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoItems.Remove(stale);
        UpdateChatTitle();
        RefreshLoopBackdrop();
        var newestUser = rows.LastOrDefault(row => row.Role == StoredMessageRole.User);
        bool generating = _graph?.Runs.Any(run => run.IsLive) == true;
        bool sent = _entranceSends.Contains(_conversationId);
        static bool IsModelTurnRow(StoredMessage candidate) =>
            candidate.Role == StoredMessageRole.Model && !candidate.Id.StartsWith("compact_", StringComparison.Ordinal);
        for (int index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            bool opaque = row.Payload.Element.TryGetProperty("segments", out var rowSegments) &&
                rowSegments.ValueKind == System.Text.Json.JsonValueKind.Array && rowSegments.EnumerateArray()
                    .Any(segment => StringValue(segment, "type") is "tool" or "hosted_tool");
            // Consecutive model rows form one turn: a continuation row hugs the row above and
            // carries no action strip; only the turn tail keeps the strip. Compact banners have
            // Model role in storage, so exclude them from turn grouping.
            bool continuation = IsModelTurnRow(row) && index > 0 && IsModelTurnRow(rows[index - 1]);
            bool turnTail = IsModelTurnRow(row) && (index == rows.Length - 1 || !IsModelTurnRow(rows[index + 1]));
            if (!_messageRows.TryGetValue(row.Id, out var cached))
            {
                bool unseen = _knownMessageRows.Add(row.Id);
                bool entering = unseen && !_loadingConversation && (row.Role == StoredMessageRole.User
                    ? row.Id == newestUser?.Id && (generating || sent)
                    : row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling ||
                        sent && row.ParentId == newestUser?.Id ||
                        _branchVisual?.TargetUser is { } target && row.ParentId == target);
                cached = (row, new WebMessageEntrance(MessageRow(row, continuation, turnTail), entering, opaque) { Tag = row.Id });
                _messageRows[row.Id] = cached;
                _messageRowFlags[row.Id] = (continuation, turnTail);
            }
            else
            {
                bool rowChanged = cached.Row != row;
                bool flagsChanged = !_messageRowFlags.TryGetValue(row.Id, out var prior) ||
                    prior.Continuation != continuation || prior.TurnTail != turnTail;
                if (rowChanged || flagsChanged)
                {
                    if (!(rowChanged && !flagsChanged && UpdateAnswerTail(cached.Control, cached.Row, row)))
                    {
                        cached.Control.Child = null;
                        cached.Control.SetForceOpaque(opaque);
                        cached.Control.Child = MessageRow(row, continuation, turnTail);
                    }
                    cached = (row, cached.Control);
                    _messageRows[row.Id] = cached;
                    _messageRowFlags[row.Id] = (continuation, turnTail);
                }
            }
            int existing = MessageColumn.Children.IndexOf(cached.Control);
            if (existing != index)
            {
                if (existing >= 0) MessageColumn.Children.RemoveAt(existing);
                MessageColumn.Children.Insert(index, cached.Control);
            }
            // Actions capture the current graph; preserving text never preserves a stale write target.
            foreach (var host in cached.Control.GetLogicalDescendants().OfType<StackPanel>().Where(control => control.Name == "MessageActionsHost").ToArray())
                UpdateMessageActions(host, row);
            foreach (var edit in cached.Control.GetLogicalDescendants().OfType<Button>().Where(control => control.Name == "EditMessage"))
                edit.IsEnabled = MessageCommandsEnabled(row);
        }
        // Leave retained rows attached across deltas. Removing and reattaching
        // the outgoing suffix restarts child visuals and invalidates its layout.
        var retainedRows = _branchVisual?.Outgoing;
        for (int i = MessageColumn.Children.Count - 1; i >= rows.Length; i--)
        {
            var child = MessageColumn.Children[i];
            if (child is WebMessageEntrance old && retainedRows?.Contains(old) == true) continue;
            if (child == _pageAnchorRoom) continue;
            MessageColumn.Children.RemoveAt(i);
        }
        if (_messageScrollMotion is { } scroll)
        {
            if (_pageAnchorRoom.Parent is null) MessageColumn.Children.Add(_pageAnchorRoom);
            var anchor = rows.LastOrDefault(row => row.Role == StoredMessageRole.User || row.Id.StartsWith("compact_", StringComparison.Ordinal));
            scroll.Synchronize(_conversationId, anchor is null ? null : _messageRows[anchor.Id].Control, rows.Length > 0, _loadingConversation,
                _branchVisual is not null || _messagePages.HasNewer || _changingMessagePage || pageAnchor is not null || ConversationSwitching && !_loadingConversation,
                _messagePages.HasNewer);
        }
        ApplyContextRollout(_retainedContextIds);
        RestorePageAnchor(pageAnchor);
        if (_branchVisual is { TargetUser: { } presented, UserVisual: { } retained } pending &&
            _messageRows.TryGetValue(presented, out var actual) && ReferenceEquals(actual.Control, retained.Control) && actual.Row.Id == presented)
            pending.Presented.TrySetResult(true);
    }
}
