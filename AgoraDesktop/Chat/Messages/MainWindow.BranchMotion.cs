using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed class BranchVisual
    {
        public required string Conversation { get; init; }
        public required long Epoch { get; init; }
        public required WebMessageEntrance[] Outgoing { get; init; }
        public string? SourceUser { get; init; }
        public string? TargetUser { get; set; }
        public string? TargetRun { get; set; }
        public (StoredMessage Row, WebMessageEntrance Control)? UserVisual { get; init; }
        public TaskCompletionSource<bool> Presented { get; } = new();
        public bool Committed { get; set; }
    }
    private BranchVisual? _branchVisual;

    private async Task RunBranchReplacementAsync(StoredMessage source, bool editing, Func<Task<ExecutionRun?>> start)
    {
        if (_branchVisual is not null || _graph is not { } graph || !MessageCommandsEnabled(source)) return;
        var path = DesktopRuntime.SelectedMessages(graph).ToList();
        int sourceIndex = path.FindIndex(row => row.Id == source.Id);
        if (sourceIndex < 0) return;
        // A regeneration can replace several assistant/tool rows in one turn.
        // Keep the real user message as the anchor and fade everything after it.
        int anchor = editing || sourceIndex == 0 ? -1 : path.FindLastIndex(sourceIndex - 1, row =>
            row.Role == StoredMessageRole.User && !(row.Payload.Element.TryGetProperty("segments", out var segments) &&
                segments.EnumerateArray().Any(segment => segment.TryGetProperty("toolResult", out _))));
        string? target = anchor >= 0 ? path[anchor].Id : null;
        int outgoingIndex = editing ? sourceIndex + 1 : anchor >= 0 ? anchor + 1 : sourceIndex;
        var outgoingIds = path.Skip(outgoingIndex).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var visual = new BranchVisual { Conversation = source.ConversationId, Epoch = _selectionEpoch,
            SourceUser = editing ? source.Id : null, TargetUser = target,
            UserVisual = editing && _messageRows.TryGetValue(source.Id, out var sourceVisual) ? sourceVisual : null,
            Outgoing = MessageColumn.Children.OfType<WebMessageEntrance>().Where(row => outgoingIds.Contains(row.Tag as string ?? "")).ToArray() };
        _branchVisual = visual;
        _messageScrollMotion?.Release();
        _submitting.Add(source.ConversationId); UpdateCommands();
        foreach (var outgoing in visual.Outgoing)
        {
            outgoing.IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(outgoing, AccessibilityView.Raw);
        }
        var scrolling = target is not null && _messageRows.TryGetValue(target, out var targetRow) && _messageScrollMotion is { } scroll
            ? scroll.ScrollBranchAsync(targetRow.Control) : null;
        ExecutionRun? run = null;
        try
        {
            await FadeBranchAsync(visual.Outgoing, 0);
            if (!ReferenceEquals(_branchVisual, visual) || _conversationId != visual.Conversation || _selectionEpoch != visual.Epoch) return;
            run = await Task.Run(start);
            if (run is null) { Notice("This conversation is busy."); return; }
            visual.TargetRun = run.Identity.RunId;
            // Admission returns before SQLite commits. Poll only this exact Run and retain the old geometry until it exists.
            while (ReferenceEquals(_branchVisual, visual) && _conversationId == visual.Conversation && _selectionEpoch == visual.Epoch)
            {
                var current = _runtime.Store.ReadSnapshot(visual.Conversation);
                bool completed = run.Completion.IsCompleted;
                // Completion can race the preceding read. Reconcile its final committed snapshot before releasing the visual owner.
                if (completed && current?.Runs.Any(value => value.Id == run.Identity.RunId) != true)
                    current = _runtime.Store.ReadSnapshot(visual.Conversation);
                if (current?.Runs.Any(value => value.Id == run.Identity.RunId) == true &&
                    DesktopRuntime.SelectedMessages(current).All(row => row.Id != source.Id))
                {
                    visual.Committed = true;
                    if (editing) visual.TargetUser = current.Messages.Single(row => row.RunId == run.Identity.RunId && row.Role == StoredMessageRole.User).Id;
                    await ReloadAsync();
                    if (editing && !await visual.Presented.Task) return;
                    if (editing && visual.TargetUser is { } user && _messageRows.TryGetValue(user, out var entered) && _messageScrollMotion is { } actor)
                    {
                        await NextBranchLayoutAsync();
                        scrolling = actor.ScrollBranchAsync(entered.Control);
                    }
                    if (scrolling is not null) await scrolling;
                    await NextBranchLayoutAsync();
                    break;
                }
                if (completed) break;
                await Task.Delay(16);
            }
        }
        catch (Exception error) { Notice("Could not change message: " + error.GetType().Name); }
        finally
        {
            if (ReferenceEquals(_branchVisual, visual))
            {
                bool restore = !visual.Committed;
                _branchVisual = null;
                if (restore) await FadeBranchAsync(visual.Outgoing, 1);
                else
                {
                    foreach (var outgoing in visual.Outgoing) MessageColumn.Children.Remove(outgoing);
                }
                foreach (var outgoing in visual.Outgoing)
                {
                    outgoing.IsHitTestVisible = true;
                    AutomationProperties.SetAccessibilityView(outgoing, AccessibilityView.Default);
                }
                _submitting.Remove(source.ConversationId);
                if (restore) _messageScrollMotion?.Release();
                await ReloadAsync();
                // The hidden old reply still contributed to Extent during the
                // branch animation. Measure the new path before handing off.
                await NextBranchLayoutAsync();
                if (_conversationId == visual.Conversation && _selectionEpoch == visual.Epoch)
                    _messageScrollMotion?.FinishBranch(!editing && !restore);
                UpdateCommands();
            }
            _submitting.Remove(source.ConversationId);
            UpdateCommands();
        }
        if (run is null) return;
        var result = await run.Completion;
        if (!result.Persisted) Notice("The generation could not be saved. Recovery is required.");
        else if (result.Error is not null) Notice("Generation failed: " + result.Error.GetType().Name);
        await ReloadAsync();
    }

    private static Task NextBranchLayoutAsync()
    {
        var completion = new TaskCompletionSource();
        Dispatcher.UIThread.Post(() => completion.TrySetResult(), DispatcherPriority.Loaded);
        return completion.Task;
    }

    private Task FadeBranchAsync(IReadOnlyList<WebMessageEntrance> rows, double target)
    {
        if (rows.Count == 0) return Task.CompletedTask;
        var completion = new TaskCompletionSource();
        var initial = rows.Select(row => row.BranchOpacity).ToArray();
        long started = Stopwatch.GetTimestamp();
        FrameTimer? clock = null;
        clock = new FrameTimer(this, () =>
        {
            double progress = Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds / 180, 0, 1);
            for (int index = 0; index < rows.Count; index++)
                rows[index].SetBranchOpacity(initial[index] + (target - initial[index]) * progress);
            if (progress < 1) return;
            clock?.Stop(); completion.TrySetResult();
        });
        clock.Start();
        return completion.Task;
    }
}
