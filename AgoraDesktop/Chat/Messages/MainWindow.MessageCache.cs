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
    private string? _messageEntranceConversation;
    private readonly Dictionary<(string Row, int Segment), MarkdownView> _markdownBodies = new();
    private readonly Dictionary<string, StackPanel> _messageActionHosts = new();
    private readonly Dictionary<string, (bool Continuation, bool TurnTail)> _messageRowFlags = new();
    private bool? _messageCommandsReady;
    private const int FreshMountThreshold = 6;

    private static bool IsModelTurnRow(StoredMessage row) =>
        row.Role == StoredMessageRole.Model && !row.Id.StartsWith("compact_", StringComparison.Ordinal);

    // Use full page indices for both the first batch and recycled controls.
    // A Compact row has model role in storage but separates adjacent turns.
    private static (bool Continuation, bool TurnTail) TurnFlags(StoredMessage[] rows, int index)
    {
        if (!IsModelTurnRow(rows[index])) return (false, false);
        return (index > 0 && IsModelTurnRow(rows[index - 1]),
            index == rows.Length - 1 || !IsModelTurnRow(rows[index + 1]));
    }

    private static bool HasToolContent(StoredMessage row) =>
        row.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(segment => StringValue(segment, "type") is "tool" or "hosted_tool");

    private WebMessageEntrance MountMessageRow(StoredMessage[] rows, int index, StoredMessage? newestUser,
        bool generating, bool sent)
    {
        var row = rows[index];
        var flags = TurnFlags(rows, index);
        bool entering = _knownMessageRows.Add(row.Id) && !_loadingConversation && (row.Role == StoredMessageRole.User
            ? row.Id == newestUser?.Id && (generating || sent)
            : row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or
                StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling ||
                sent && row.ParentId == newestUser?.Id ||
                _branchVisual?.TargetUser is { } target && row.ParentId == target);
        // MessageRow sets up the current actions and edit eligibility once.
        var body = MessageRow(row, flags.Continuation, flags.TurnTail);
        var control = new WebMessageEntrance(body, entering, HasToolContent(row)) { Tag = row.Id };
        _messageRows[row.Id] = (row, control);
        _messageRowFlags[row.Id] = flags;
        control.SizeChanged += (_, _) => _viewport.QueueMessageWindow();
        _viewport.RestoreHorizontalPositions(row.Id, control);
        return control;
    }

    private StackPanel MessageActionHost(StoredMessage row)
    {
        if (!_messageActionHosts.TryGetValue(row.Id, out var host))
        {
            host = new StackPanel { Name = "MessageActionsHost" };
            if (row.Role == StoredMessageRole.Model) host.Children.Add(new WebAssistantActions());
            _messageActionHosts.Add(row.Id, host);
        }
        if (row.Role == StoredMessageRole.User && host.Parent is Panel parent) parent.Children.Remove(host);
        UpdateMessageActions(host, row);
        return host;
    }

    private void UpdateMessageActions(StackPanel host, StoredMessage row)
    {
        if (row.Role == StoredMessageRole.Model)
        {
            bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            // Error is still a settled generation boundary: Android shows the same assistant
            // actions on it and renders GenerationErrorBar above them.
            var tail = MessagePresentation.StreamingTail(row, live,
                _composerSends.IsStopping(_conversationId), UiText.Language);
            ((WebAssistantActions)host.Children[0]).Update(live ? null : AnswerActions(row), !live,
                tail.Visible, ReducedMotion);
        }
        else
        {
            host.Children.Clear();
            if (MessageActions(row) is { } actions) host.Children.Add(actions);
        }
    }

    private MarkdownView AnswerMarkdown(StoredMessage row, string answer, int segment, bool streaming, int sourceOffset = 0)
    {
        var key = (row.Id, segment);
        if (!_markdownBodies.TryGetValue(key, out var view))
        {
            _markdownBodies.Add(key, view = new MarkdownView
            {
                AllowHtmlPreview = row.Role == StoredMessageRole.Model,
                HtmlImages = _viewport.Images.Bind(System.IO.Path.Combine(_runtime.Paths.Root, "media"), row),
                HtmlSearchActive = _threadSearch is not null
            });
            view.Rendered += PaintThreadSearch;
        }
        if (row.Role == StoredMessageRole.Model) BindMarkdownMedia(view, row, "answer", sourceOffset);
        bool active = row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error or StoredMessageStatus.Stopped);
        view.SetCitations(CitationSegments.Read(row.Payload.Element).ToArray(), sourceOffset, OpenSources,
            active && row.Payload.Json.Contains("deepSeekEndpoint", StringComparison.Ordinal));
        view.Update(answer, streaming);
        return view;
    }

    // An answer delta must leave the live text, math, and thinking cards in the
    // visual tree. Rebuild only when the structure before the answer changes.
    private static bool UpdateAnswerTail(WebMessageEntrance entrance, StoredMessage previous, StoredMessage row)
    {
        if (row.Role != StoredMessageRole.Model || row.Status is StoredMessageStatus.Stopped or StoredMessageStatus.Error ||
            previous.Status is not (StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling) ||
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
        // Bottom sheet mode merges earlier answer segments in the same presenter.
        view.Update(view.Source[..^before.Length] + answer, row.Status != StoredMessageStatus.Success);
        return true;
    }

    private void ReconcileMessageRows()
    {
        _viewport.Mount.Cancel();
        if (_windowClosed || _closingRuntime) return;
        if (_messageEntranceConversation != _conversationId)
        {
            _messageEntranceConversation = _conversationId;
            _knownMessageRows.Clear();
            _expandedUserMessages.Clear();
        }
        var pathRows = _path?.Visible.ToArray() ?? [];
        RefreshCompactDetails(pathRows);
        RefreshSegmentDetails(pathRows);
        var (rows, pageAnchor) = _viewport.SetPath(pathRows, _graphCosts, _composerSends.IsEntering(_conversationId));
        if (_branchVisual is { TargetRun: { } targetRun, TargetUser: { } targetUser, UserVisual: { } sourceUser })
        {
            var replacement = rows.FirstOrDefault(row => row.Id == targetUser && row.Role == StoredMessageRole.User && row.RunId == targetRun);
            if (replacement is not null)
            {
                if (!_messageRows.TryGetValue(replacement.Id, out var transferred) || !ReferenceEquals(transferred.Control, sourceUser.Control))
                {
                    _messageRows.Remove(sourceUser.Row.Id);
                    _messageRows[replacement.Id] = sourceUser;
                    sourceUser.Control.Tag = replacement.Id;
                    _knownMessageRows.Add(replacement.Id);
                }
            }
        }
        UpdateChatTitle();
        RefreshLoopBackdrop();
        RealizeMessageRows(rows, pageAnchor, viewportOnly: false);
    }

    private void RealizeMessageRows(StoredMessage[] rows, (string Id, double Offset)? pageAnchor, bool viewportOnly)
    {
        var indices = _viewport.UpdateIndices(pageAnchor, viewportOnly);
        if (indices == null) return;
        var liveIds = indices.Select(i => rows[i].Id).ToHashSet(StringComparer.Ordinal);
        // Never bind a cached Markdown control to a different branch's row.
        foreach (var i in indices)
        {
            var row = rows[i];
            // Editing deliberately transfers the outgoing user's visual to a
            // new ID. Only test reuse when the durable ID itself stayed fixed.
            if (_messageRows.TryGetValue(row.Id, out var old) && old.Row.Id == row.Id &&
                !MessageLayout.SameOwner(old.Row, row))
                liveIds.Remove(row.Id);
        }
        foreach (var stale in _messageRows.Keys.Where(id => !liveIds.Contains(id)).ToArray())
        {
            _viewport.Layout.SaveHorizontalPositions(stale, _messageRows[stale].Control);
            _messageRows.Remove(stale);
        }
        foreach (var stale in _markdownBodies.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray())
        {
            var view = _markdownBodies[stale];
            view.HtmlImages?.Retire();
            view.Rendered -= PaintThreadSearch;
            _markdownBodies.Remove(stale);
        }
        foreach (var stale in _messageActionHosts.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _messageActionHosts.Remove(stale);
        foreach (var stale in _messageRowFlags.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _messageRowFlags.Remove(stale);
        foreach (var stale in _retryActivities.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _retryActivities.Remove(stale);
        foreach (var stale in _infoGroups.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoGroups.Remove(stale);
        foreach (var stale in _infoCards.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoCards.Remove(stale);
        foreach (var stale in _infoItems.Keys.Where(key => !liveIds.Contains(key.Row)).ToArray()) _infoItems.Remove(stale);
        var newestUser = rows.LastOrDefault(row => row.Role == StoredMessageRole.User);
        bool generating = _graph?.Runs.Any(run => run.IsLive) == true;
        bool sent = _composerSends.IsEntering(_conversationId);
        bool commandsReady = _configuration is not null && !generating && !ConversationSwitching &&
            _branchVisual is null && !IsSubmitting(_conversationId);
        bool commandsChanged = _messageCommandsReady != commandsReady;
        _messageCommandsReady = commandsReady;
        if (!_viewport.Layout.VirtualPage && _branchVisual is null && rows.Length > FreshMountThreshold &&
            rows.All(row => !_messageRows.ContainsKey(row.Id)))
        {
            _viewport.Mount.Start(rows.Length, index => MountMessageRow(rows, index, newestUser, generating, sent),
                () =>
                {
                    _viewport.Synchronize(restoringAnchor: false);
                    ApplyContextRollout(_retainedContextIds);
                },
                error => Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name)));
            return;
        }
        foreach (int index in indices)
        {
            var row = rows[index];
            if (!_messageRows.TryGetValue(row.Id, out var cached))
            {
                MountMessageRow(rows, index, newestUser, generating, sent);
                continue;
            }
            var flags = TurnFlags(rows, index);
            bool rowChanged = cached.Row != row;
            bool flagsChanged = !_messageRowFlags.TryGetValue(row.Id, out var prior) || prior != flags;
            if (rowChanged || flagsChanged)
            {
                if (!(rowChanged && !flagsChanged &&
                    (UpdateAnswerTail(cached.Control, cached.Row, row) || UpdateCompactTail(cached.Control, row))))
                {
                    cached.Control.SetForceOpaque(HasToolContent(row));
                    if (IsModelTurnRow(row) && cached.Control.Child is StackPanel panel)
                    {
                        panel.Margin = new Avalonia.Thickness(8, flags.Continuation ? 0 : 8, 8, 8);
                        PresentAssistantRow(panel, row, flags.TurnTail);
                    }
                    else
                    {
                        cached.Control.Child = null;
                        cached.Control.Child = MessageRow(row, flags.Continuation, flags.TurnTail);
                    }
                }
                _messageRows[row.Id] = (row, cached.Control);
                _messageRowFlags[row.Id] = flags;
            }
            // Actions capture the current graph; preserving text never preserves a stale write target.
            // Rebuilding strips on every stream delta destroys the hovered button and its pointer
            // state, so refresh them only when the row or the command surface changed.
            if (rowChanged || commandsChanged) RefreshMessageCommands(cached.Control, row);
        }
        _viewport.Layout.PresentWindow(indices, _branchVisual?.Outgoing);
        if (!viewportOnly) _viewport.Synchronize(pageAnchor != null);
        ApplyContextRollout(_retainedContextIds);
        if (viewportOnly)
        {
            if (_threadSearch != null) PaintThreadSearch();
            return;
        }
        _viewport.RestorePageAnchor(pageAnchor);
        _viewport.QueueMessageWindow();
    }

    private void RefreshMountedMessageCommands()
    {
        if (_branchVisual != null || _closingRuntime || _windowClosed) return;
        foreach (var row in _messageRows.Values.ToArray()) RefreshMessageCommands(row.Control, row.Row);
    }

    private void RefreshMessageCommands(Control container, StoredMessage row)
    {
        foreach (var host in container.GetLogicalDescendants().OfType<StackPanel>().Where(control => control.Name == "MessageActionsHost").ToArray())
            UpdateMessageActions(host, row);
        foreach (var edit in container.GetLogicalDescendants().OfType<Button>().Where(control => control.Name == "EditMessage"))
            edit.IsEnabled = MessageCommandsEnabled(row);
    }
}
