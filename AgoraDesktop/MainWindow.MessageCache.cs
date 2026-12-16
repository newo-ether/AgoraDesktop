using System;
using System.Collections.Generic;
using System.Linq;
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
            bool live = row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            ((WebAssistantActions)host.Children[0]).Update(MessageActions(row), !live,
                live && !row.Payload.Element.TryGetProperty("statusDetail", out _) && StringValue(row.Payload.Element, "text").Length > 0, ReducedMotion);
            host.IsVisible = row.Status != StoredMessageStatus.Error;
        }
        else
        {
            host.Children.Clear();
            if (MessageActions(row) is { } actions) host.Children.Add(actions);
        }
    }

    private MarkdownView AnswerMarkdown(StoredMessage row, string answer, int segment)
    {
        var key = (row.Id, segment);
        if (!_markdownBodies.TryGetValue(key, out var view))
        {
            _markdownBodies.Add(key, view = new MarkdownView());
            view.Rendered += PaintThreadSearch;
        }
        if (view.Parent is Panel parent) parent.Children.Remove(view);
        view.Update(answer, row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling);
        return view;
    }

    private void ReconcileMessageRows()
    {
        if (_messageEntranceConversation != _conversationId)
        {
            _messageEntranceConversation = _conversationId;
            _knownMessageRows.Clear();
        }
        var pathRows = _graph is null ? [] : DesktopRuntime.SelectedMessages(_graph).ToArray();
        var rows = SelectMessagePage(pathRows).Where(row =>
            !(row.Role == StoredMessageRole.User && row.Payload.Element.TryGetProperty("segments", out var segments) &&
            segments.EnumerateArray().Any(segment => segment.TryGetProperty("toolResult", out _)))).ToArray();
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
        foreach (var stale in _retryActivities.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _retryActivities.Remove(stale);
        foreach (var stale in _infoGroups.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoGroups.Remove(stale);
        foreach (var stale in _infoCards.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoCards.Remove(stale);
        foreach (var stale in _infoItems.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoItems.Remove(stale);
        UpdateChatTitle();
        RefreshLoopBackdrop();
        var newestUser = rows.LastOrDefault(row => row.Role == StoredMessageRole.User);
        bool generating = _graph?.Runs.Any(run => run.IsLive) == true;
        bool sent = _entranceSends.Contains(_conversationId);
        for (int index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            bool opaque = row.Payload.Element.TryGetProperty("segments", out var rowSegments) &&
                rowSegments.ValueKind == System.Text.Json.JsonValueKind.Array && rowSegments.EnumerateArray()
                    .Any(segment => StringValue(segment, "type") is "tool" or "hosted_tool");
            if (!_messageRows.TryGetValue(row.Id, out var cached))
            {
                bool unseen = _knownMessageRows.Add(row.Id);
                bool entering = unseen && !_loadingConversation && (row.Role == StoredMessageRole.User
                    ? row.Id == newestUser?.Id && (generating || sent)
                    : row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling ||
                        sent && row.ParentId == newestUser?.Id);
                cached = (row, new WebMessageEntrance(MessageRow(row), entering, opaque) { Tag = row.Id });
                _messageRows[row.Id] = cached;
            }
            else if (cached.Row != row)
            {
                cached.Control.Child = null;
                cached.Control.SetForceOpaque(opaque);
                cached.Control.Child = MessageRow(row);
                cached = (row, cached.Control);
                _messageRows[row.Id] = cached;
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
        while (MessageColumn.Children.Count > rows.Length) MessageColumn.Children.RemoveAt(MessageColumn.Children.Count - 1);
        if (_messageScrollMotion is { } scroll)
        {
            if (_branchVisual is { } visual)
                foreach (var outgoing in visual.Outgoing.Where(control => !MessageColumn.Children.Contains(control)))
                    MessageColumn.Children.Add(outgoing);
            if (!_messagePages.HasNewer) MessageColumn.Children.Add(scroll.TailMinimum);
            MessageColumn.Children.Add(_pageAnchorRoom);
            var anchor = rows.LastOrDefault(row => row.Role == StoredMessageRole.User || row.Id.StartsWith("compact_", StringComparison.Ordinal));
            scroll.Synchronize(_conversationId, anchor is null ? null : _messageRows[anchor.Id].Control, rows.Length > 0, _loadingConversation, _branchVisual is not null || _messagePages.HasNewer || _changingMessagePage || pageAnchor is not null || ConversationSwitching && !_loadingConversation);
        }
        ApplyContextRollout(_retainedContextIds);
        RestorePageAnchor(pageAnchor);
        if (_branchVisual is { TargetUser: { } presented, UserVisual: { } retained } pending &&
            _messageRows.TryGetValue(presented, out var actual) && ReferenceEquals(actual.Control, retained.Control) && actual.Row.Id == presented)
            pending.Presented.TrySetResult(true);
    }
}
