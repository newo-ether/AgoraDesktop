using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.LogicalTree;

using static AgoraDesktop.MessageFields;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void DetailBackClick(object? sender, RoutedEventArgs e) { e.Handled = true; _segments.BackDetails(); }
    internal void RefreshSegmentDetails(StoredMessage[] path) => _segments.RefreshSegmentDetails(path);

    private readonly MountedMessages _mounted = new();
    private const int FreshMountThreshold = 6;

    private static bool HasToolContent(StoredMessage row) =>
        row.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(segment => StringValue(segment, "type") is "tool" or "hosted_tool");

    private MessageEntrance MountMessageRow(StoredMessage[] rows, int index, StoredMessage? newestUser,
        bool generating, bool sent)
    {
        var row = rows[index];
        var flags = MountedMessages.TurnFlags(rows, index);
        bool entering = _mounted.FirstAppearance(row.Id) && !_loadingConversation && (row.Role == StoredMessageRole.User
            ? row.Id == newestUser?.Id && (generating || sent)
            : row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or
                StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling ||
                sent && row.ParentId == newestUser?.Id ||
                _branchVisual?.TargetUser is { } target && row.ParentId == target);
        // MessageRow sets up the current actions and edit eligibility once.
        var body = MessageRow(row, flags.Continuation, flags.TurnTail);
        var control = new MessageEntrance(body, entering, HasToolContent(row)) { Tag = row.Id };
        _mounted.Rows[row.Id] = (row, control);
        _mounted.RememberFlags(row.Id, flags);
        control.SizeChanged += (_, _) => _viewport.QueueMessageWindow();
        _viewport.RestoreHorizontalPositions(row.Id, control);
        return control;
    }

    private StackPanel MessageActionHost(StoredMessage row)
    {
        if (!_mounted.ActionHosts.TryGetValue(row.Id, out var host))
        {
            host = new StackPanel { Name = "MessageActionsHost" };
            if (row.Role == StoredMessageRole.Model) host.Children.Add(new AssistantActionRow());
            _mounted.ActionHosts.Add(row.Id, host);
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
            ((AssistantActionRow)host.Children[0]).Update(live ? null : AnswerActions(row), !live,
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
        if (!_mounted.Bodies.TryGetValue(key, out var view))
        {
            _mounted.Bodies.Add(key, view = new MarkdownView
            {
                AllowHtmlPreview = row.Role == StoredMessageRole.Model,
                HtmlImages = _viewport.Images.Bind(System.IO.Path.Combine(_runtime.Paths.Root, "media"), row),
                HtmlSearchActive = _search.IsOpen
            });
            view.Rendered += _search.Paint;
        }
        if (row.Role == StoredMessageRole.Model) _media.BindMarkdownMedia(view, row, "answer", sourceOffset);
        bool active = row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error or StoredMessageStatus.Stopped);
        view.SetCitations(CitationSegments.Read(row.Payload.Element).ToArray(), sourceOffset, _citations.OpenSources,
            active && row.Payload.Json.Contains("deepSeekEndpoint", StringComparison.Ordinal));
        view.Update(answer, streaming);
        return view;
    }

    // An answer delta must leave the live text, math, and thinking cards in the
    // visual tree. Rebuild only when the structure before the answer changes.
    private static bool UpdateAnswerTail(MessageEntrance entrance, StoredMessage previous, StoredMessage row)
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
        _mounted.SwitchTo(_conversationId);
        var pathRows = _path?.Visible.ToArray() ?? [];
        RefreshCompactDetails(pathRows);
        RefreshSegmentDetails(pathRows);
        var (rows, pageAnchor) = _viewport.SetPath(pathRows, _graphCosts, _composerSends.IsEntering(_conversationId));
        if (_branchVisual is { TargetRun: { } targetRun, TargetUser: { } targetUser, UserVisual: { } sourceUser })
        {
            var replacement = rows.FirstOrDefault(row => row.Id == targetUser && row.Role == StoredMessageRole.User && row.RunId == targetRun);
            if (replacement is not null)
            {
                _mounted.Transfer(sourceUser, replacement.Id);
            }
        }
        UpdateChatTitle();
        _loopBackdrop.Refresh();
        RealizeMessageRows(rows, pageAnchor, viewportOnly: false);
    }

    private void RealizeMessageRows(StoredMessage[] rows, (string Id, double Offset)? pageAnchor, bool viewportOnly)
    {
        var indices = _viewport.UpdateIndices(pageAnchor, viewportOnly);
        if (indices == null) return;
        _mounted.Retain(rows, indices, _viewport.Layout, _search.Paint);
        var newestUser = rows.LastOrDefault(row => row.Role == StoredMessageRole.User);
        bool generating = _graph?.Runs.Any(run => run.IsLive) == true;
        bool sent = _composerSends.IsEntering(_conversationId);
        bool commandsReady = _configuration is not null && !generating && !ConversationSwitching &&
            _branchVisual is null && !IsSubmitting(_conversationId);
        bool commandsChanged = _mounted.UpdateReadiness(commandsReady);
        if (!_viewport.Layout.VirtualPage && _branchVisual is null && rows.Length > FreshMountThreshold &&
            rows.All(row => !_mounted.Rows.ContainsKey(row.Id)))
        {
            _viewport.Mount.Start(rows.Length, index => MountMessageRow(rows, index, newestUser, generating, sent),
                () =>
                {
                    _viewport.Synchronize(restoringAnchor: false);
                    ApplyContextRollout();
                },
                error => Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name)));
            return;
        }
        foreach (int index in indices)
        {
            var row = rows[index];
            if (!_mounted.Rows.TryGetValue(row.Id, out var cached))
            {
                MountMessageRow(rows, index, newestUser, generating, sent);
                continue;
            }
            var flags = MountedMessages.TurnFlags(rows, index);
            bool rowChanged = cached.Row != row;
            bool flagsChanged = _mounted.FlagsChanged(row.Id, flags);
            if (rowChanged || flagsChanged)
            {
                if (!(rowChanged && !flagsChanged &&
                    (UpdateAnswerTail(cached.Control, cached.Row, row) || UpdateCompactTail(cached.Control, row))))
                {
                    cached.Control.SetForceOpaque(HasToolContent(row));
                    if (MountedMessages.IsModelTurnRow(row) && cached.Control.Child is StackPanel panel)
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
                _mounted.Rows[row.Id] = (row, cached.Control);
                _mounted.RememberFlags(row.Id, flags);
            }
            // Actions capture the current graph; preserving text never preserves a stale write target.
            // Rebuilding strips on every stream delta destroys the hovered button and its pointer
            // state, so refresh them only when the row or the command surface changed.
            if (rowChanged || commandsChanged) RefreshMessageCommands(cached.Control, row);
        }
        _viewport.Layout.PresentWindow(indices, _branchVisual?.Outgoing);
        if (!viewportOnly) _viewport.Synchronize(pageAnchor != null);
        ApplyContextRollout();
        if (viewportOnly)
        {
            if (_search.IsOpen) _search.Paint();
            return;
        }
        _viewport.RestorePageAnchor(pageAnchor);
        _viewport.QueueMessageWindow();
    }

    private void RefreshMountedMessageCommands()
    {
        if (_branchVisual != null || _closingRuntime || _windowClosed) return;
        foreach (var row in _mounted.Rows.Values.ToArray()) RefreshMessageCommands(row.Control, row.Row);
    }

    private void RefreshMessageCommands(Control container, StoredMessage row)
    {
        foreach (var host in container.GetLogicalDescendants().OfType<StackPanel>().Where(control => control.Name == "MessageActionsHost").ToArray())
            UpdateMessageActions(host, row);
        foreach (var edit in container.GetLogicalDescendants().OfType<Button>().Where(control => control.Name == "EditMessage"))
            edit.IsEnabled = MessageCommandsEnabled(row);
    }

    private MaterialMoreMenu? _moreMenu => _menus.Current;

    private void OpenMessageMenu(Control anchor, IEnumerable<MaterialMenuItem> entries, bool above = false,
        Action? onClosed = null, Point? at = null) => _menus.Open(anchor, entries, above, onClosed, at);

    private MaterialMenuItem[] UserMenuEntries(StoredMessage row) =>
    [
        new("CopyMessage", UiText.Get("Copy"), CopyGeometry, async () => await CopyMessageAsync(row),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("EditMessage", UiText.Get("Edit"), EditGeometry, async () => await EditRowAsync(row), MessageCommandsEnabled(row)),
        new("SelectMessageText", UiText.Get("Select Text"), RoundedIcons.SelectAll,
            () => ShowSelectableText(StringValue(row.Payload.Element, "text")),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("MessageInfo", UiText.Get("Info"), InfoGeometry, () => _messageDialogs.ShowMessageInfo(row)),
        new("DeleteMessage", UiText.Get("Delete"), DeleteGeometry,
            async () => await DeleteMessageAsync(row, row), MessageMutationAllowed(row), true)
    ];

    private void ShowSelectableText(string text)
    {
        DetailLayer.Open(UiText.Get("Select Text"));
        var body = Body(text);
        body.FontSize = 14;
        DetailContent.Children.Add(body);
    }
}
