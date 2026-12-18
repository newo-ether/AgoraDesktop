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
    private int _reloadQueued;
    private long _reloadVersion;
    private bool _drainingStoreChanges;

    private void OnStoreChanged(string conversationId)
    {
        if (_windowClosed) return;
        if (System.Threading.Interlocked.Exchange(ref _reloadQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(DrainStoreChanges);
    }

    // Keep at most one read in flight for streaming checkpoints. A new delta
    // requests a follow-up read without invalidating every snapshot in flight.
    private async void DrainStoreChanges()
    {
        if (_drainingStoreChanges) return;
        _drainingStoreChanges = true;
        try
        {
            while (!_windowClosed && System.Threading.Interlocked.Exchange(ref _reloadQueued, 0) != 0)
                await ReloadAsync();
        }
        finally { _drainingStoreChanges = false; }
    }

    private async Task ReloadAsync(bool recover = false)
    {
        if (_windowClosed) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        var version = ++_reloadVersion;
        try
        {
            var data = await Task.Run(async () => (
                Conversations: _runtime.Store.ReadConversations(creationOrder: true),
                Generating: _runtime.ReadGeneratingConversations(),
                Graph: recover ? await _runtime.OpenAsync(id) : _runtime.Store.ReadSnapshot(id)));
            if (_windowClosed || epoch != _selectionEpoch || version != _reloadVersion) return;
            _agentChats = data.Conversations.Where(c => SqliteConversationStore.AgentParent(c) != null).ToArray();
            _conversations = data.Conversations.Where(c => SqliteConversationStore.AgentParent(c) == null)
                .OrderByDescending(c => c.LastUpdated).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
            _generatingConversations = data.Generating;
            if (data.Graph == null && _graph?.Conversation.Id == id && _agentParent == null)
            {
                SelectConversation(null);
                return;
            }
            _graph = data.Graph;
            if (_graph == null && _agentParent != null && _conversations.FirstOrDefault(c => c.Id == _agentParent) is { } parent)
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
            _loadingConversation = false;
            UpdateCommands();
            if (data.Graph?.Conversation is { HasUnreadGeneration: true } seen && seen.Id == _conversationId)
                await Task.Run(() => _runtime.Store.MarkGenerationRead(seen));
        }
        catch (Exception error)
        {
            if (epoch == _selectionEpoch && version == _reloadVersion)
            {
                _loadingConversation = false;
                _branchVisual?.Presented.TrySetResult(false);
            }
            Notice("Could not read conversation: " + error.GetType().Name);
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

    private readonly HashSet<string> _stoppingChats = new();
    private bool EmptyComposer => string.IsNullOrWhiteSpace(DraftInput.Text) && _composerDraft.Attachments.Count == 0;
    private bool ShouldStop => EmptyComposer && _graph?.Runs.Any(r => r.IsLive) == true;

    private void UpdateCommands()
    {
        if (_windowClosed || SendButton is null) return;
        bool stop = ShouldStop;
        _composerSends.TryGetValue(_draftOwner, out var submission);
        bool waiting = submission?.Waiting == true;
        bool submitting = ComposerLocked || _stoppingChats.Contains(_conversationId) || _selectingModel;
        bool ready = !ConversationSwitching && _branchVisual is null && !_loadingConversation;
        bool valid = !_composerDraft.Attachments.Any(item => item.State is not ("processing" or "ready"));
        SendButton.IsEnabled = ready && (waiting || !submitting && (stop || valid && _configuration is not null &&
            (!EmptyComposer || _queued.Length > 0)));
        ModelButton.IsEnabled = ready && !submitting;
        // Admission owns a frozen revision. Let the user prepare the next draft while it settles.
        DraftInput.IsReadOnly = !ready || _closingRuntime;
        AttachButton.IsEnabled = ready && !ComposerLocked;
        UpdateComposerVisuals(submitting, waiting, stop);
        UpdateVoiceActions(ready && !submitting && !waiting);
    }

    private (bool Busy, bool Waiting, bool Stop, bool Enabled, bool ValidModel)? _composerState;
    private WebCircularProgress? _busyGlyph;
    private long _busyRevision;
    private IDisposable? _modelInk, _sendInk, _sendFill;
    private void UpdateComposerVisuals(bool busy, bool waiting, bool stop)
    {
        var state = (busy, waiting, stop, SendButton.IsEnabled, _configuration is not null);
        if (_composerState == state) return;
        var previous = _composerState;
        _composerState = state;
        string action = waiting ? "Cancel" : stop ? "Stop" : "Send";
        Avalonia.Automation.AutomationProperties.SetName(SendButton, action);
        if (previous?.ValidModel != (_configuration is not null))
        {
            _modelInk?.Dispose();
            _modelInk = ModelButton.Bind(ForegroundProperty, this.GetResourceObservable(_configuration is null ? "InvalidModelInk" : "Primary"));
        }
        if (previous?.Enabled != SendButton.IsEnabled)
        {
            _sendFill?.Dispose(); _sendInk?.Dispose();
            _sendFill = SendButton.Bind(BackgroundProperty, this.GetResourceObservable(SendButton.IsEnabled ? "Primary" : "SurfaceVariant"));
            _sendInk = SendButton.Bind(ForegroundProperty, this.GetResourceObservable(SendButton.IsEnabled ? "OnPrimary" : "Muted"));
        }
        static void Fade(Control glyph, bool visible)
        {
            glyph.Transitions ??= new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200) }
            };
            glyph.Opacity = visible ? 1 : 0;
        }
        Fade(SendGlyph, !busy && !stop);
        Fade(StopGlyph, !busy && stop);
        if (busy)
        {
            _busyRevision++;
            if (_busyGlyph is null)
            {
                _busyGlyph = new WebCircularProgress(24, 3, ReducedMotion) { Opacity = 0 };
                SendSlot.Children.Add(_busyGlyph);
            }
            _busyGlyph.Foreground = waiting ? Brushes.White : Brushes.Gray;
            Fade(_busyGlyph, true);
        }
        else if (_busyGlyph is { } outgoing && previous?.Busy == true)
        {
            Fade(outgoing, false);
            _ = RetireProgressAsync(outgoing, _busyRevision);
        }
    }

    private async Task RetireProgressAsync(WebCircularProgress glyph, long revision)
    {
        await Task.Delay(220);
        if (_busyGlyph != glyph || revision != _busyRevision || _composerState?.Busy == true) return;
        SendSlot.Children.Remove(glyph);
        _busyGlyph = null;
    }

    private async void SendOrStop(object? sender, RoutedEventArgs e)
    {
        if (_closingRuntime || InterceptVoiceSend(sender) || !SendButton.IsEnabled) return;
        if (_composerSends.TryGetValue(_draftOwner, out var pending))
        {
            if (pending.Waiting) pending.Cancel.Cancel();
            return;
        }
        if (ConversationSwitching || _submitting.Contains(_conversationId)) return;
        if (EmptyComposer)
        {
            var owner = _conversationId;
            bool stop = ShouldStop;
            if (!_stoppingChats.Add(owner)) return;
            if (stop) _messageScrollMotion?.Release();
            UpdateCommands();
            try
            {
                var session = _runtime.Host.OpenConversation(owner);
                if (stop) await session.StopAsync();
                else if (_queued.Length > 0) await session.RetryGuidanceAsync();
                if (owner == _conversationId) await ReloadAsync();
            }
            catch (Exception error) { Notice(error.Message); }
            finally { _stoppingChats.Remove(owner); UpdateCommands(); }
            return;
        }
        if (_configuration is null) return;
        AttachQueue();
        var id = _conversationId;
        var epoch = _selectionEpoch;
        string draftOwner = _draftOwner;
        long draftEpoch = _draftEpoch;
        var configuration = _configuration;
        _submitting.Add(id);
        UpdateCommands();
        FrozenComposerInput frozen;
        try
        {
            frozen = await _runtime.DraftWriter.FreezeAsync(draftOwner, draftEpoch);
        }
        catch (Exception error)
        {
            _submitting.Remove(id);
            Notice("Draft save failed: " + error.GetType().Name);
            UpdateCommands();
            return;
        }
        if (_windowClosed || _closingRuntime || epoch != _selectionEpoch || draftOwner != _draftOwner)
        {
            _submitting.Remove(id);
            UpdateCommands();
            return;
        }
        var submission = new ComposerSubmission(frozen, id);
        var cancel = submission.Cancel;
        _composerSends.Add(frozen.Owner, submission);
        bool pendingAdmission = true;
        _entranceSends.Add(id);
        UpdateCommands(); RenderComposerAttachments();
        try
        {
            var receipt = await _runtime.SendComposerInputAsync(frozen,id,configuration,cancel.Token,()=>
                Dispatcher.UIThread.Post(()=> { if (_windowClosed) return; submission.Waiting=false; UpdateCommands(); RenderComposerAttachments(); }));
            if (receipt.Run is null && !receipt.Queued) { Notice("This conversation is busy."); return; }
            if (_composerSends.TryGetValue(frozen.Owner, out var active) && ReferenceEquals(active, submission)) _composerSends.Remove(frozen.Owner);
            // Edits typed during admission belong to the next draft. Flush them
            // before a successful first send transfers its owner to the new chat.
            while (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch &&
                _draftOwner == frozen.Owner && frozen.Owner == "new-chat" &&
                _runtime.DraftWriter.PendingText(frozen.Owner, draftEpoch) is not null)
                await _runtime.DraftWriter.FreezeAsync(frozen.Owner, draftEpoch);
            if (!_closingRuntime && !_windowClosed && _draftOwner == frozen.Owner && _draftEpoch == draftEpoch)
            {
                if (frozen.Owner == "new-chat" && epoch == _selectionEpoch && id == _conversationId)
                {
                    _runtime.MoveComposerDraft(frozen.Owner, id);
                    _draftOwner = id;
                }
                RestoreComposerDraft(_draftOwner);
            }
            _submitting.Remove(id); pendingAdmission = false;
            await ReloadAsync();
            if (receipt.Queued) return;
            var result = await receipt.Run!.Completion;
            if (!result.Persisted) Notice("The generation could not be saved. Recovery is required.");
            else if (result.Error is not null) Notice("Generation failed: " + result.Error.GetType().Name);
            else if (frozen.Owner == "new-chat" && _runtime.AutoGenerateTitle)
                _ = GenerateDrawerTitleAsync(id, automatic: true);
            await ReloadAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (SyncScopeChangedException) { Notice(UiText.Get("Review sync")); }
        catch (Exception error) { Notice("Could not send message: " + error.GetType().Name); }
        finally
        {
            if (_composerSends.TryGetValue(frozen.Owner, out var active) && ReferenceEquals(active, submission)) _composerSends.Remove(frozen.Owner);
            cancel.Dispose();
            if (pendingAdmission) _submitting.Remove(id);
            _entranceSends.Remove(id); UpdateCommands(); RenderComposerAttachments();
        }
    }

    private void Notice(string text) => (_settingsShell?.NoticeBar ?? Snackbar).Show(text, ReducedMotion);

    private void ShowOptions(object? sender, RoutedEventArgs e)
    {
        OpenPageActions();
    }

    internal DesktopLifetime? Lifetime { get; set; }
    internal Task ExitAsync() => Lifetime?.ExitAsync() ?? CloseRuntimeAsync();

    private bool _closingRuntime;
    internal async Task CloseRuntimeAsync()
    {
        _closingRuntime = true;
        DisposePeerSync();
        try { await _runtime.DisposeAsync(); }
        catch (Exception error) { Notice("Exit could not settle all writes: " + error.GetType().Name); }
        _runtime.Store.Changed -= OnStoreChanged;
        _runtime.AgentActivityChanged -= OnStoreChanged;
        _runtime.ShellConfirmation.Changed -= ShellInteractionChanged;
        _runtime.Questions.Changed -= ShellInteractionChanged;
    }
}
