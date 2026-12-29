using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private BranchVisual? _branchVisual;
    private CancellationTokenSource? _branchDisplay;

    private bool CurrentPage(string id, long epoch) =>
        !_windowClosed && !_closingRuntime && _conversationId == id && _selectionEpoch == epoch;

    private void CancelBranchDisplay()
    {
        _branchDisplay?.Cancel();
        _branchDisplay = null;
        if (_branchVisual is not { } visual) return;
        _branchVisual = null;
        _messageScrollMotion?.Release();
        visual.Release();
    }

    private async Task RunBranchReplacementAsync(StoredMessage source, string? edited, OpenAiChatConfiguration configuration)
    {
        if (_windowClosed || _closingRuntime || _graph is not { } graph || !MessageCommandsEnabled(source)) return;
        var path = DesktopRuntime.SelectedMessages(graph).Where(DesktopRuntime.IsVisibleMessage).ToList();
        int sourceIndex = path.FindIndex(row => row == source);
        if (sourceIndex < 0) return;
        bool editing = edited != null;
        // A regeneration can replace several assistant/tool rows in one turn.
        int anchor = editing || sourceIndex == 0 ? -1 : path.FindLastIndex(sourceIndex - 1, row =>
            row.Role == StoredMessageRole.User);
        string? target = anchor >= 0 ? path[anchor].Id : null;
        int outgoingIndex = editing ? sourceIndex + 1 : anchor >= 0 ? anchor + 1 : sourceIndex;
        var outgoingIds = path.Skip(outgoingIndex).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var visual = new BranchVisual { Conversation = source.ConversationId, Epoch = _selectionEpoch,
            Offset = MessageScroll.Offset, TargetUser = target,
            UserVisual = editing && _messageRows.TryGetValue(source.Id, out var sourceVisual) ? sourceVisual : null,
            Outgoing = MessageColumn.Children.OfType<WebMessageEntrance>().Where(row => outgoingIds.Contains(row.Tag as string ?? "")).ToArray() };
        _branchDisplay?.Cancel();
        using var display = _branchDisplay = new CancellationTokenSource();
        bool Current() => !display.IsCancellationRequested && CurrentPage(visual.Conversation, visual.Epoch);
        _branchVisual = visual;
        _reloadVersion++; // Discard any snapshot taken before this click.
        BranchReplacement? change = null;
        try
        {
            try
            {
                _messageScrollMotion?.Release();
                UpdateCommands();
                visual.Begin();
                var scrolling = target is not null && _messageRows.TryGetValue(target, out var targetRow) && _messageScrollMotion is { } scroll
                    ? scroll.ScrollBranchAsync(targetRow.Control) : null;
                await visual.FadeAsync(this, false, ReducedMotion, display.Token);
                if (!Current()) return;
                change = await Task.Run(() => _runtime.ReplaceBranchAsync(graph, source, edited, configuration));
                if (!Current()) return;
                if (change is null) { Notice(UiText.Get("This conversation is busy.")); return; }
                await change.WaitForAdmissionAsync(display.Token);
                if (!Current()) return;

                // Consume the same background projection used for ordinary reloads.
                // No store notification can publish the new path before acceptance.
                await ReloadAsync(branch: visual, replacement: change);
                if (!Current() || !visual.Committed) return;
                if (editing && visual.TargetUser is { } user)
                {
                    await NextBranchLayoutAsync();
                    if (!Current()) return;
                    if (_messageRows.TryGetValue(user, out var entered) && _messageScrollMotion is { } actor)
                        scrolling = actor.ScrollBranchAsync(entered.Control);
                }
                if (scrolling is not null) await scrolling.WaitAsync(display.Token);
                await NextBranchLayoutAsync();
            }
            finally
            {
                if (ReferenceEquals(_branchVisual, visual))
                {
                    try
                    {
                        if (!visual.Committed)
                        {
                            _messageScrollMotion?.Release();
                            MessageScroll.Offset = visual.Offset;
                            await visual.FadeAsync(this, true, ReducedMotion, display.Token);
                        }
                    }
                    finally
                    {
                        if (ReferenceEquals(_branchVisual, visual))
                        {
                            _branchVisual = null;
                            if (visual.Committed)
                                foreach (var outgoing in visual.Outgoing) MessageColumn.Children.Remove(outgoing);
                            visual.Release();
                            UpdateCommands();
                            ReconcileMessageRows();
                            ResumeBranchReloads();
                        }
                    }
                    await NextBranchLayoutAsync();
                    if (Current()) _messageScrollMotion?.FinishBranch(visual.Committed && !editing);
                }
            }
            if (!Current() || change == null) return;
            var settlement = await change.Completion.WaitAsync(display.Token);
            if (!Current() || change.Resolve(_graph) == null) return;
            ReportSettlement(settlement, UiText.Get("Could not change message"));
        }
        catch (OperationCanceledException) when (display.IsCancellationRequested) { /* The page detached. */ }
        catch (Exception error)
        {
            if (Current()) Notice(UiText.Detail(UiText.Get("Could not change message"), error.GetType().Name));
        }
        finally
        {
            if (ReferenceEquals(_branchDisplay, display)) _branchDisplay = null;
        }
    }

    private static Task NextBranchLayoutAsync()
    {
        var completion = new TaskCompletionSource();
        Dispatcher.UIThread.Post(() => completion.TrySetResult(), DispatcherPriority.Loaded);
        return completion.Task;
    }
}
