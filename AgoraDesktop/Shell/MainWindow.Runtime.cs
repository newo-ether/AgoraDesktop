using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Avalonia;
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
        _graphCosts = MessagePages.EstimateCosts(path.Visible.Where(row => row.Status is StoredMessageStatus.Transcribing
            or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling));
        _voice.Conversation.Call?.Observe(_graph, merged);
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
                ? await Task.Run(() => MessagePages.EstimateCosts(path.Visible.Where(row => recover || row.Status is StoredMessageStatus.Transcribing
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
                if (previousPayload != _graph?.Conversation.Payload) _capsules.Refresh();
                _graphCosts = costs;
                if (_graph is { } live && live.Conversation.ModelId != _models.Presented)
                    _ = _models.LoadChatModelAsync(live.Conversation.ModelId);
                _voice.Conversation.Call?.Observe(_graph);
                RenderGraph();
                return;
            }
            _catalog = data.Catalog;
            if (data.Graph == null && _graph?.Conversation.Id == id && _capsules.AgentParent == null)
            {
                SelectConversation(null);
                return;
            }
            _path = data.Path;
            _graphCosts = costs;
            if (_graph == null && _capsules.AgentParent != null && _catalog.Find(_capsules.AgentParent) is { } parent)
            {
                SelectConversation(parent);
                Notice(UiText.Get("This subagent was deleted by its parent conversation."));
                return;
            }
            if (_graph is { } loaded)
            {
                if (loaded.Conversation.ModelId != _models.Presented) _ = _models.LoadChatModelAsync(loaded.Conversation.ModelId);
            }
            _capsules.Refresh();
            _voice.Conversation.Call?.Observe(_graph);
            _drawer.Render();
            RenderGraph();
            bool mounted = await _viewport.Mount.Completion;
            if (!CurrentPage(id, epoch) || version != _reloadVersion) return;
            _loadingConversation = false;
            UpdateCommands();
            if (mounted && data.Graph?.Conversation is { HasUnreadGeneration: true } seen && seen.Id == _conversationId)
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

    private ChatFrameTransition? _chatFrameTransition;
    private void RenderGraph()
    {
        bool welcome = _graph is null && !_loadingConversation;
        _chatFrameTransition!.Apply(welcome, () =>
        {
            ReconcileMessageRows();
            _search.Refresh();
            _welcome.Show(welcome);
            MessageScroll.IsVisible = !welcome;
        });
        RefreshContextUsage();
        UpdateCommands();
        _scrollFeedback.Update();
    }

    // Pending admission and stop leases survive editor replacement.
    private readonly ComposerSubmissions _composerSends = new();
    private bool IsSubmitting(string id) => _branchVisual?.Conversation == id || _composerSends.IsSubmitting(id);
    private bool ComposerBusy => _composerSends.Pending(ComposerHost.Session.Owner) != null || IsSubmitting(_conversationId);
    private bool ComposerLocked => ComposerHost.Session == null || !ComposerHost.Session.Current || ComposerBusy;
    private bool ShouldStop => ComposerHost.Empty && _graph?.Runs.Any(run => run.IsLive) == true;

    private void UpdateCommands()
    {
        if (_windowClosed || ComposerHost?.Session == null) return;
        var actions = ComposerHost.UpdateAvailability(
            ready: !_closingRuntime && !ConversationSwitching && _branchVisual is null && !_loadingConversation,
            busy: ComposerBusy, transitioning: _composerSends.IsStopping(_conversationId) || _models.Selecting,
            waiting: _composerSends.Pending(ComposerHost.Session.Owner)?.Waiting == true,
            live: _graph?.Runs.Any(run => run.IsLive) == true, queued: QueueHost.HasItems,
            configured: _configuration is not null);
        var send = _voice.Resolve(actions, _configuration != null, ComposerHost.Empty, QueueHost.HasItems);
        ComposerHost.PresentSend(send, _configuration is not null, _closingRuntime);
        if (!_closingRuntime) _voice.Present(actions.VoiceReady, _composerExpanded, () => SetComposerExpanded(false));
    }

    private async void SendOrStop(object? sender, RoutedEventArgs e)
    {
        if (_closingRuntime || _voice.Intercept(sender, _models.Presented) || !SendButton.IsEnabled) return;
        await SubmitComposerAsync();
    }

    private async Task SubmitComposerAsync(SpokenSubmission? spoken = null, VoiceSendDraft? dictation = null)
    {
        if (_closingRuntime || _windowClosed || spoken?.Token.IsCancellationRequested == true) return;
        if (_composerSends.Pending(ComposerHost.Session.Owner) is { } pending)
        {
            if (spoken == null && dictation == null && pending.Waiting) pending.Cancel();
            return;
        }
        if (ConversationSwitching || IsSubmitting(_conversationId)) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        bool Current() => CurrentPage(id, epoch);
        if (spoken == null && ComposerHost.Empty)
        {
            if (dictation != null || !_composerSends.BeginStop(id)) return;
            var target = _graph?.Runs.FirstOrDefault(run => run.IsLive);
            if (target != null) _messageScrollMotion?.Release();
            UpdateCommands();
            try
            {
                var queue = QueueHost.Observe(_runtime, id);
                if (target != null) await queue.StopAsync(target.Id);
                else await queue.RetryAsync();
                if (Current()) await ReloadAsync();
            }
            catch (Exception error)
            {
                if (Current()) Notice(UiText.Detail(UiText.Get("Could not change message"), error.GetType().Name));
            }
            finally { _composerSends.EndStop(id); UpdateCommands(); }
            return;
        }
        if (!ComposerHost.Session.Current || _configuration is not { } configuration) return;
        QueueHost.Observe(_runtime, id);
        var composer = ComposerHost.Session;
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
                spoken != null && !_voice.Conversation.Matches(spoken, frozen) ||
                dictation != null && (dictation.Model != _models.Presented ||
                    !dictation.Matches(frozen.Owner, frozen.Text, frozen.Attachments))) return;
            submission.WaitForImports();
            UpdateCommands();
            var receipt = await composer.SubmitAsync(frozen, id, configuration, token, () =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!submission.Committing() || _windowClosed || _closingRuntime || ComposerHost.Session.Owner != draftOwner) return;
                    UpdateCommands();
                }), spoken?.Input, spoken?.Draft.Pair);
            if (receipt.Run is null && !receipt.Queued)
            {
                if (Current()) Notice(UiText.Get("This conversation is busy."));
                return;
            }
            var completion = receipt.Run?.ObserveCompletionAsync();
            if (spoken != null && _voice.Conversation.Call == spoken.Call)
                _ = spoken.Call.FollowReplyAsync(receipt, () => _graph, () => ReloadAsync());
            if (await composer.AfterAdmissionAsync(id) is { } destination && Current())
                ComposerHost.Mount(destination);
            else if (!_windowClosed && !_closingRuntime && ComposerHost.Session.Owner == draftOwner && ComposerHost.Session.Epoch == composer.Epoch)
                // A re-opened editor sees its own durable text plus pending edits.
                // The old submission must never transfer that editor into its chat.
                ComposerHost.Mount(draftOwner);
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
        _context.Dispose();
        ComposerHost.Dispose();
        QueueHost.Disconnect();
        _search.Close();
        _presentation.Dispose();
        _runtime.ShellConfirmation.Changed -= _prompts.Changed;
        _runtime.Questions.Changed -= _prompts.Changed;
        _providerSession.Dispose();
        StopSettings();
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
            // Runtime disposal joins this task and reports any listener failure after local writes drain.
            _ = _runtime.RemoteServices.CloseAsync();
            Release(DetachRuntimeObservers);
            Release(_viewport.Dispose);
            Release(() => _conversationCover?.Cancel());
            Release(CancelBranchDisplay);
            Release(CloseRemoteSettings);
            var audio = _voice.CloseAsync(Release);
            Release(UpdateCommands);
            var peerActions = _peerNavigation.Session.CloseAsync();
            var archives = _archiveActivity.CloseAsync();
            try { await PendingSettingsWork; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            try { await audio; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            try { await archives; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            try { await peerActions; }
            catch (Exception error) { failures.Add(error.GetType().Name); }
            await Drain(_runtime);
            if (failures.Count > 0 && !_windowClosed)
                Notice(UiText.Detail(UiText.Get("Exit could not settle all writes"), string.Join(", ", failures)));
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
}
