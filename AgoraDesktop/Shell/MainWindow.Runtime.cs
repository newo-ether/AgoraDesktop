using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ChatCatalog _catalog = ChatCatalog.Empty;
    private ChatPath? _path;
    private long _lastStoreReloadAt;
    private long _reloadVersion;
    private bool _loadingConversation;

    private void BeginSelection(bool loading)
    {
        _viewport.EndSelection();
        CancelFreshMount();
        _loadingConversation = loading;
    }
    private Dictionary<string, int>? _graphCosts;

    // A branch taking the outgoing visuals invalidates any older read in flight.
    private void InvalidatePendingReload() => _reloadVersion++;

    private void OnStoreChanged(string id) => _presentation.Invalidate(id);

    // The subscription coalesces concurrent invalidations. Delay on the UI cadence
    // before taking this batch so none can be lost during an in-flight read.
    private async void DrainStoreChanges()
    {
        try
        {
            long elapsed = Environment.TickCount64 - _lastStoreReloadAt;
            if (elapsed is >= 0 and < 50) await Task.Delay(50 - (int)elapsed);
            if (_windowClosed || _closingRuntime || _branchVisual != null ||
                !_presentation.TakeChanges(_conversationId, out bool onlyCurrent)) return;
            _lastStoreReloadAt = Environment.TickCount64;
            await ReloadAsync(liveOnly: onlyCurrent && !_loadingConversation && _graph?.Runs.Any(r => r.IsLive) == true);
        }
        finally { _presentation.EndRead(_windowClosed || _closingRuntime || _branchVisual != null); }
    }

    private void DrainStreamingCheckpoints()
    {
        if (!_windowClosed && !_closingRuntime && _presentation.TakePatch() is { } update)
            ApplyStreamingCheckpoint(update);
    }

    private void ApplyStreamingCheckpoint(StreamingCheckpointUpdate update)
    {
        if (_windowClosed || _loadingConversation) return;
        if (_path?.Patch(update, out var merged) is not { } path) return;
        _path = path;
        _graphCosts = WebMessagePages.EstimateCosts(path.Visible.Where(row => row.Status is StoredMessageStatus.Transcribing
            or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling));
        ObserveVoiceReply(merged);
        RenderGraph();
        UpdateCommands();
    }

    private async Task ReloadAsync(bool recover = false, BranchVisual? branch = null,
        BranchReplacement? replacement = null, bool liveOnly = false)
    {
        if (_windowClosed || _closingRuntime) return;
        if (branch == null && _branchVisual != null)
        {
            // Keep the pre-click geometry stable until the owning commit is observed.
            OnStoreChanged(_conversationId);
            return;
        }
        var id = _conversationId;
        var epoch = _selectionEpoch;
        var version = ++_reloadVersion;
        using var refresh = _presentation.HoldRefresh();
        try
        {
            var data = await _presentation.ReadAsync(id, recover, liveOnly, replacement);
            var costs = data.Path is { } path && (recover || data.Catalog == null)
                ? await Task.Run(() => WebMessagePages.EstimateCosts(path.Visible.Where(row => recover || row.Status is StoredMessageStatus.Transcribing
                        or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling)))
                : null;
            if (!CurrentPage(id, epoch) || version != _reloadVersion || !ReferenceEquals(branch, _branchVisual)) return;
            if (branch != null)
            {
                if (data.Target == null) { OnStoreChanged(id); return; }
                branch.Commit(replacement!, data.Target);
            }
            if (data.Catalog == null)
            {
                var previousPayload = _graph?.Conversation.Payload;
                _path = data.Path;
                if (previousPayload != _graph?.Conversation.Payload) RefreshToolsRow();
                _graphCosts = costs;
                if (_graph is { } live && live.Conversation.ModelId != _presentedModel)
                    RefreshChatModel(live.Conversation.ModelId);
                ObserveVoiceReply();
                RenderGraph();
                return;
            }
            _catalog = data.Catalog;
            if (data.Graph == null && _graph?.Conversation.Id == id && _agentParent == null)
            {
                SelectConversation(null);
                return;
            }
            _path = data.Path;
            _graphCosts = costs;
            if (_graph == null && _agentParent != null && _catalog.Find(_agentParent) is { } parent)
            {
                SelectConversation(parent);
                Notice(UiText.Get("This subagent was deleted by its parent conversation."));
                return;
            }
            if (_graph is { } loaded)
            {
                if (loaded.Conversation.ModelId != _presentedModel) RefreshChatModel(loaded.Conversation.ModelId);
            }
            RefreshToolsRow();
            ObserveVoiceReply();
            RenderConversations();
            RenderGraph();
            var mount = _freshMountCompletion;
            if (!mount.IsCompleted) await mount;
            if (!CurrentPage(id, epoch) || version != _reloadVersion) return;
            _loadingConversation = false;
            UpdateCommands();
            if (data.Graph?.Conversation is { HasUnreadGeneration: true } seen && seen.Id == _conversationId)
                await _presentation.MarkReadAsync(seen);
        }
        catch (Exception error)
        {
            if (CurrentPage(id, epoch) && version == _reloadVersion)
            {
                _loadingConversation = false;
                if (branch != null) OnStoreChanged(id);
                Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name));
            }
        }
    }

    private WebChatFrameTransition? _chatFrameTransition;
    private void RenderGraph()
    {
        bool welcome = _graph is null && !_loadingConversation;
        _chatFrameTransition!.Apply(welcome, () =>
        {
            ReconcileMessageRows();
            RefreshThreadSearch();
            SetWelcomeVisible(welcome);
            MessageScroll.IsVisible = !welcome;
        });
        RefreshContextUsage();
        UpdateCommands();
        UpdateScrollBottom();
    }

    private bool EmptyComposer => string.IsNullOrWhiteSpace(DraftInput.Text) && _composer.Draft.Attachments.Count == 0;
    private bool ShouldStop => EmptyComposer && _graph?.Runs.Any(r => r.IsLive) == true;

    private void UpdateCommands()
    {
        if (_windowClosed || SendButton is null || _composer == null) return;
        bool stop = ShouldStop;
        bool waiting = _composerSends.Pending(_composer.Owner)?.Waiting == true;
        bool submitting = ComposerBusy || _composerSends.IsStopping(_conversationId) || _selectingModel;
        bool ready = !_closingRuntime && !ConversationSwitching && _branchVisual is null && !_loadingConversation;
        bool editable = ready && _composer.Current;
        bool valid = editable && !_composer.Draft.Attachments.Any(item => item.State is not ("processing" or "ready"));
        bool enabled = ready && (waiting || !submitting && (stop || valid && _configuration is not null &&
            (!EmptyComposer || HasQueuedMessages)));
        ModelButton.IsEnabled = editable && !submitting;
        // Admission owns a frozen revision. Let the user prepare the next draft while it settles.
        DraftInput.IsReadOnly = !editable;
        AttachButton.IsEnabled = ready && !ComposerLocked;
        var send = ResolveSendButton(submitting, waiting, stop, enabled, editable && !submitting && !waiting);
        SendButton.IsEnabled = !_closingRuntime && send.Actionable;
        UpdateComposerVisuals(submitting, waiting, stop, send);
        UpdateVoiceActions(editable && !submitting && !waiting, send);
    }

    private (bool Busy, bool Waiting, bool Stop, bool ValidModel, SendButtonState Send)? _composerState;
    private WebCircularProgress? _busyGlyph;
    private long _busyRevision;
    private IDisposable? _modelInk, _sendInk, _sendFill, _busyInk;
    private void UpdateComposerVisuals(bool busy, bool waiting, bool stop, SendButtonState send)
    {
        var state = (busy, waiting, stop, _configuration is not null, send);
        if (_composerState == state) return;
        var previous = _composerState;
        _composerState = state;
        Avalonia.Automation.AutomationProperties.SetName(SendButton, UiText.Get(send.Action));
        if (previous?.ValidModel != (_configuration is not null))
        {
            _modelInk?.Dispose();
            _modelInk = ModelButton.Bind(ForegroundProperty, this.GetResourceObservable(_configuration is null ? "InvalidModelInk" : "Primary"));
        }
        if (previous?.Send != send)
        {
            _sendFill?.Dispose(); _sendInk?.Dispose();
            _sendFill = SendButton.Bind(BackgroundProperty, this.GetResourceObservable(send.Actionable ? "Primary" : "SurfaceVariant"));
            _sendInk = SendButton.Bind(ForegroundProperty, this.GetResourceObservable(send.Actionable ? "OnPrimary" : "Muted"));
            FadeSendGlyph(SendGlyph, send.Glyph == ComposerGlyph.Send);
            FadeSendGlyph(StopGlyph, send.Glyph == ComposerGlyph.Stop);
            FadeSendGlyph(VoiceGlyph, send.Glyph == ComposerGlyph.Voice);
            FadeSendGlyph(CallEndGlyph, send.Glyph == ComposerGlyph.CallEnd);
        }
        if (send.Glyph == ComposerGlyph.Busy)
        {
            _busyRevision++;
            if (_busyGlyph is null)
            {
                _busyGlyph = new WebCircularProgress(24, 3, ReducedMotion) { Opacity = 0 };
                SendSlot.Children.Add(_busyGlyph);
            }
            _busyInk?.Dispose();
            _busyInk = _busyGlyph.Bind(WebCircularProgress.ForegroundProperty,
                this.GetResourceObservable(send.Actionable ? "OnPrimary" : "Muted"));
            FadeSendGlyph(_busyGlyph, true);
        }
        else if (_busyGlyph is { } outgoing && previous?.Send.Glyph == ComposerGlyph.Busy)
        {
            FadeSendGlyph(outgoing, false);
            _ = RetireProgressAsync(outgoing, _busyRevision);
        }
    }

    // Compose Crossfade: 200 ms linear between the send button's icons.
    private static void FadeSendGlyph(Control glyph, bool visible)
    {
        glyph.Transitions ??= new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200), Easing = new LinearEasing() }
        };
        glyph.Opacity = visible ? 1 : 0;
    }

    private async Task RetireProgressAsync(WebCircularProgress glyph, long revision)
    {
        await Task.Delay(220);
        if (_busyGlyph != glyph || revision != _busyRevision || _composerState?.Send.Glyph == ComposerGlyph.Busy) return;
        SendSlot.Children.Remove(glyph);
        _busyGlyph = null;
        _busyInk?.Dispose();
        _busyInk = null;
    }

    private async void SendOrStop(object? sender, RoutedEventArgs e)
    {
        if (_closingRuntime || InterceptVoiceSend(sender) || !SendButton.IsEnabled) return;
        await SubmitComposerAsync();
    }

    private async Task SubmitComposerAsync(SpokenSubmission? spoken = null, VoiceSendDraft? dictation = null)
    {
        if (_closingRuntime || _windowClosed || spoken?.Token.IsCancellationRequested == true) return;
        if (_composerSends.Pending(_composer.Owner) is { } pending)
        {
            if (spoken == null && dictation == null && pending.Waiting) pending.Cancel();
            return;
        }
        if (ConversationSwitching || IsSubmitting(_conversationId)) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        bool Current() => CurrentPage(id, epoch);
        if (spoken == null && EmptyComposer)
        {
            if (dictation != null || !_composerSends.BeginStop(id)) return;
            var target = _graph?.Runs.FirstOrDefault(run => run.IsLive);
            if (target != null) _messageScrollMotion?.Release();
            UpdateCommands();
            try
            {
                AttachQueue();
                if (target != null) await _queue!.StopAsync(target.Id);
                else await _queue!.RetryAsync();
                if (Current()) await ReloadAsync();
            }
            catch (Exception error)
            {
                if (Current()) Notice(UiText.Detail(UiText.Get("Could not change message"), error.GetType().Name));
            }
            finally { _composerSends.EndStop(id); UpdateCommands(); }
            return;
        }
        if (!_composer.Current || _configuration is not { } configuration) return;
        AttachQueue();
        var composer = _composer;
        string draftOwner = composer.Owner;
        var submission = _composerSends.Begin(draftOwner, id);
        var token = submission.Token;
        var revoke = spoken?.Token.Register(submission.Cancel);
        bool freezing = true;
        try
        {
            UpdateCommands();
            var frozen = await composer.FreezeAsync();
            freezing = false;
            if (!Current() || !composer.Current ||
                spoken != null && !VoiceDraftMatches(spoken, frozen) ||
                dictation != null && (dictation.Model != _presentedModel ||
                    !dictation.Matches(frozen.Owner, frozen.Text, frozen.Attachments))) return;
            submission.WaitForImports();
            UpdateCommands();
            RenderComposerAttachments();
            var receipt = await composer.SubmitAsync(frozen, id, configuration, token, () =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!submission.Committing() || _windowClosed || _closingRuntime || _composer.Owner != draftOwner) return;
                    UpdateCommands();
                    RenderComposerAttachments();
                }), spoken?.Input, spoken?.Draft.Pair);
            if (receipt.Run is null && !receipt.Queued)
            {
                if (Current()) Notice(UiText.Get("This conversation is busy."));
                return;
            }
            var completion = receipt.Run?.ObserveCompletionAsync();
            if (spoken != null) _ = FollowVoiceReplyAsync(spoken.Call, receipt);
            if (await composer.AfterAdmissionAsync(id) is { } destination && Current())
                RestoreComposerDraft(destination);
            else if (!_windowClosed && !_closingRuntime && _composer.Owner == draftOwner && _composer.Epoch == composer.Epoch)
                // A re-opened editor sees its own durable text plus pending edits.
                // The old submission must never transfer that editor into its chat.
                RestoreComposerDraft(draftOwner);
            submission.ReleaseDraft();
            if (Current()) await ReloadAsync();
            if (completion == null || receipt.Queued || !Current()) return;
            var settlement = await completion;
            if (Current()) ReportSettlement(settlement, UiText.Get("Could not send message"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SyncScopeChangedException) { if (Current()) Notice(UiText.Get("Review sync")); }
        catch (Exception error)
        {
            if (Current()) Notice(UiText.Detail(freezing ? UiText.Get("Draft save failed") : UiText.Get("Could not send message"), error.GetType().Name));
        }
        finally
        {
            revoke?.Dispose();
            submission.Dispose();
            if (!_windowClosed && !_closingRuntime)
            {
                UpdateCommands();
                if (_composer.Owner == draftOwner || Current()) RenderComposerAttachments();
            }
        }
    }

    private void ReportSettlement(ExecutionSettlement settlement, string action)
    {
        if (settlement.Failure is { } failure)
            Notice(UiText.Detail(action, failure.GetType().Name));
        else if (settlement.Result is { Persisted: false })
            Notice(UiText.Get("The generation could not be saved. Recovery is required."));
        else if (settlement.Result?.Error is { } error)
            Notice(UiText.Detail(UiText.Get("Generation failed"), error.GetType().Name));
    }

    private void Notice(string text) => (_settingsShell?.NoticeBar ?? Snackbar).Show(text, ReducedMotion);

    private void ShowOptions(object? sender, RoutedEventArgs e)
    {
        OpenPageActions();
    }

    internal DesktopLifetime? Lifetime { get; set; }
    internal Task ExitAsync() => Lifetime?.ExitAsync() ?? CloseRuntimeAsync();

    private Task? _runtimeClose;
    private bool _closingRuntime => _runtimeClose != null;

    internal Task CloseRuntimeAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess()) return Dispatcher.UIThread.InvokeAsync(CloseRuntimeAsync);
        if (_runtimeClose != null) return _runtimeClose;
        // Cancellation and disposal can invoke the exit callback synchronously.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtimeClose = completion.Task;
        _ = DrainRuntimeAsync(completion);
        return _runtimeClose;
    }

    private void DetachRuntimeObservers()
    {
        _composer?.Detach();
        _runtime.DraftWriter.Failed -= DraftSaveFailed;
        _presentation.Dispose();
        _runtime.ShellConfirmation.Changed -= ShellInteractionChanged;
        _runtime.Questions.Changed -= ShellInteractionChanged;
        StopProviderAccounts();
        StopToolSettings();
        _runtime.ComposerDraftChanged -= OnComposerDraftChanged;
    }

    private async Task DrainRuntimeAsync(TaskCompletionSource completion)
    {
        List<string> failures = [];
        void Release(Action action)
        {
            try { action(); }
            catch (Exception error) { failures.Add(error.GetType().Name); }
        }
        async Task Drain(IAsyncDisposable owner)
        {
            try { await owner.DisposeAsync(); }
            catch (Exception error) { failures.Add(error.GetType().Name); }
        }
        try
        {
            Release(DetachRuntimeObservers);
            Release(CancelFreshMount);
            Release(_viewport.Dispose);
            Release(() => _conversationCover?.Cancel());
            Release(CancelBranchDisplay);
            Release(DetachQueue);
            Release(CloseRemoteSettings);
            Release(StopVoiceSession);
            Release(UpdateCommands);
            var peerActions = _peerSettingsActions.CloseAsync();
            var archives = _archiveActivity.CloseAsync();
            try { await PendingSettingsWork; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            try { await archives; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            try { await peerActions; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            Release(DisposePeerSync);
            if (_remoteServer != null) await Drain(_remoteServer);
            await Drain(_runtime);
            if (failures.Count > 0 && !_windowClosed)
                Notice(UiText.Detail(UiText.Get("Exit could not settle all writes"), string.Join(", ", failures)));
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
}
