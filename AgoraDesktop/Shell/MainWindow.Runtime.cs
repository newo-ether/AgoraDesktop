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
    private const int StoreReloadIntervalMs = 50;
    private readonly HashSet<string> _dirtyConversations = new(StringComparer.Ordinal);
    private readonly object _dirtyGate = new();
    private int _reloadQueued;
    private int _reloadArmed;
    private long _lastStoreReloadAt;
    private long _reloadVersion;
    private bool _drainingStoreChanges;
    private Dictionary<string, int>? _graphCosts;

    private void OnStoreChanged(string conversationId)
    {
        if (_windowClosed) return;
        lock (_dirtyGate) _dirtyConversations.Add(conversationId);
        System.Threading.Interlocked.Exchange(ref _reloadQueued, 1);
        if (System.Threading.Interlocked.Exchange(ref _reloadArmed, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            System.Threading.Interlocked.Exchange(ref _reloadArmed, 0);
            ScheduleStoreReload();
        });
    }

    // Stream checkpoints arrive many times per second. Collapse them onto a shared
    // display cadence instead of reading the database once per token.
    private void ScheduleStoreReload()
    {
        if (_windowClosed || _drainingStoreChanges) return;
        long now = Environment.TickCount64;
        long elapsed = now - _lastStoreReloadAt;
        if (elapsed < 0 || elapsed >= StoreReloadIntervalMs)
        {
            _lastStoreReloadAt = now;
            DrainStoreChanges();
            return;
        }
        if (System.Threading.Interlocked.Exchange(ref _reloadArmed, 1) != 0) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(StoreReloadIntervalMs - elapsed) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            System.Threading.Interlocked.Exchange(ref _reloadArmed, 0);
            if (_windowClosed) return;
            _lastStoreReloadAt = Environment.TickCount64;
            DrainStoreChanges();
        };
        timer.Start();
    }

    // Keep at most one read in flight for streaming checkpoints. A new delta
    // requests a follow-up read without invalidating every snapshot in flight.
    private void DrainStoreChanges()
    {
        if (_windowClosed || _drainingStoreChanges) return;
        if (System.Threading.Interlocked.Exchange(ref _reloadQueued, 0) == 0) return;
        string[] dirty;
        lock (_dirtyGate)
        {
            dirty = _dirtyConversations.ToArray();
            _dirtyConversations.Clear();
        }
        _ = ReloadStoreChangesAsync(dirty);
    }

    private async Task ReloadStoreChangesAsync(string[] dirty)
    {
        _drainingStoreChanges = true;
        try
        {
            bool live = _graph?.Runs.Any(run => run.IsLive) == true;
            bool currentOnly = dirty.Length > 0 && dirty.All(id => id == _conversationId);
            if (live && currentOnly && !_loadingConversation)
            {
                bool stillLive = await ReloadGraphOnlyAsync(_conversationId);
                if (!stillLive) await ReloadAsync();
            }
            else await ReloadAsync();
        }
        finally { _drainingStoreChanges = false; }
        if (!_windowClosed && System.Threading.Volatile.Read(ref _reloadQueued) != 0)
            ScheduleStoreReload();
    }

    // In-flight snapshots arrive from the worker at the display cadence. They patch
    // the in-memory graph directly so the visible stream never waits on a database read.
    private StreamingCheckpointUpdate? _pendingStreaming;
    private int _streamingPosted;

    private void OnStreamingCheckpoint(StreamingCheckpointUpdate update)
    {
        if (_windowClosed) return;
        if (!string.Equals(update.ConversationId, System.Threading.Volatile.Read(ref _conversationId), StringComparison.Ordinal)) return;
        System.Threading.Volatile.Write(ref _pendingStreaming, update);
        if (System.Threading.Interlocked.Exchange(ref _streamingPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(DrainStreamingCheckpoints);
    }

    private void DrainStreamingCheckpoints()
    {
        System.Threading.Interlocked.Exchange(ref _streamingPosted, 0);
        while (!_windowClosed && System.Threading.Volatile.Read(ref _pendingStreaming) is { } update)
        {
            System.Threading.Volatile.Write(ref _pendingStreaming, null);
            ApplyStreamingCheckpoint(update);
        }
    }

    private void ApplyStreamingCheckpoint(StreamingCheckpointUpdate update)
    {
        if (_windowClosed || _loadingConversation) return;
        if (!string.Equals(update.ConversationId, _conversationId, StringComparison.Ordinal)) return;
        if (_graph is not { } graph) return;
        int index = -1;
        for (int i = 0; i < graph.Messages.Count; i++)
            if (string.Equals(graph.Messages[i].Id, update.MessageId, StringComparison.Ordinal)) { index = i; break; }
        if (index < 0) return;
        var previous = graph.Messages[index];
        if (previous.Status is not (StoredMessageStatus.Transcribing or StoredMessageStatus.Sending
            or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling)) return;
        string payload;
        try { payload = CheckpointPayloadMerge.Merge(previous.Payload.Json, update.Patch); }
        catch (System.Text.Json.JsonException) { return; }
        var messages = new StoredMessage[graph.Messages.Count];
        for (int i = 0; i < messages.Length; i++) messages[i] = graph.Messages[i];
        messages[index] = new StoredMessage(previous.Id, previous.ConversationId, previous.ParentId, previous.RunId,
            previous.RunSequence, previous.Role, update.Status, previous.Timestamp, previous.ModelName,
            previous.ConsumedAtPass, new JsonObjectPayload(payload));
        _graph = new DurableGraphSnapshot(graph.Conversation, graph.Runs, messages,
            graph.MessageSelections, graph.RunSelections);
        _graphCosts = WebMessagePages.EstimateCosts(DesktopRuntime.SelectedMessages(_graph)
            .Where(DesktopRuntime.IsVisibleMessage).Where(row => row.Status is StoredMessageStatus.Transcribing
                or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling));
        ObserveVoiceReply(messages[index]);
        RenderGraph();
        UpdateCommands();
    }

    // A streaming checkpoint only changes the live model row of the displayed
    // conversation. Skip the conversation list read and drawer rebuild until settlement.
    private async Task<bool> ReloadGraphOnlyAsync(string id)
    {
        var epoch = _selectionEpoch;
        var version = ++_reloadVersion;
        try
        {
            var state = await Task.Run(() =>
            {
                var graph = _runtime.Store.ReadSnapshot(id);
                Dictionary<string, int>? costs = null;
                if (graph is not null)
                    costs = WebMessagePages.EstimateCosts(DesktopRuntime.SelectedMessages(graph)
                        .Where(DesktopRuntime.IsVisibleMessage).Where(row => row.Status is StoredMessageStatus.Transcribing
                            or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling));
                return (Graph: graph, Costs: costs);
            });
            if (_windowClosed || epoch != _selectionEpoch || version != _reloadVersion) return true;
            var previousPayload = _graph?.Conversation.Payload;
            _graph = state.Graph;
            if (previousPayload != _graph?.Conversation.Payload) RefreshToolsRow();
            _graphCosts = state.Costs;
            if (_graph is { } loaded && loaded.Conversation.ModelId != _presentedModel)
                RefreshChatModel(loaded.Conversation.ModelId);
            _loadingConversation = false;
            ObserveVoiceReply();
            RenderGraph();
            UpdateCommands();
            return _graph?.Runs.Any(run => run.IsLive) == true;
        }
        catch (Exception error)
        {
            Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name));
            return true;
        }
    }

    private async Task ReloadAsync(bool recover = false)
    {
        if (_windowClosed) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        var version = ++_reloadVersion;
        try
        {
            var data = await Task.Run(async () =>
            {
                var conversations = _runtime.ReadChatCatalog(creationOrder: true);
                var generating = _runtime.ReadGeneratingConversations();
                var graph = recover ? await _runtime.OpenAsync(id) : _runtime.Store.ReadSnapshot(id);
                // Paging estimates token costs across the history. Do it next to
                // the store read instead of blocking the UI thread on switch.
                var costs = recover && graph is not null
                    ? WebMessagePages.EstimateCosts(DesktopRuntime.SelectedMessages(graph).Where(DesktopRuntime.IsVisibleMessage))
                    : null;
                return (Conversations: conversations, Generating: generating, Graph: graph, Costs: costs);
            });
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
            _graphCosts = data.Costs;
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
            var mount = _freshMountCompletion;
            if (!mount.IsCompleted) await mount;
            if (_windowClosed || epoch != _selectionEpoch || version != _reloadVersion) return;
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
            Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name));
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
        bool enabled = ready && (waiting || !submitting && (stop || valid && _configuration is not null &&
            (!EmptyComposer || _queued.Length > 0)));
        ModelButton.IsEnabled = ready && !submitting;
        // Admission owns a frozen revision. Let the user prepare the next draft while it settles.
        DraftInput.IsReadOnly = !ready || _closingRuntime;
        AttachButton.IsEnabled = ready && !ComposerLocked;
        var send = ResolveSendButton(submitting, waiting, stop, enabled, ready && !submitting && !waiting);
        SendButton.IsEnabled = send.Actionable;
        UpdateComposerVisuals(submitting, waiting, stop, send);
        UpdateVoiceActions(ready && !submitting && !waiting, send);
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
        if (_closingRuntime || spoken?.Token.IsCancellationRequested == true) return;
        if (_composerSends.TryGetValue(_draftOwner, out var pending))
        {
            if (spoken == null && dictation == null && pending.Waiting) pending.Cancel.Cancel();
            return;
        }
        if (ConversationSwitching || _submitting.Contains(_conversationId)) return;
        if (spoken == null && EmptyComposer)
        {
            if (dictation != null) return;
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
            Notice(UiText.Detail(UiText.Get("Draft save failed"), error.GetType().Name));
            UpdateCommands();
            return;
        }
        if (_windowClosed || _closingRuntime || epoch != _selectionEpoch || draftOwner != _draftOwner ||
            spoken != null && !VoiceDraftMatches(spoken, frozen) ||
            dictation != null && (dictation.Model != _presentedModel ||
                !dictation.Matches(frozen.Owner, frozen.Text, frozen.Attachments)))
        {
            _submitting.Remove(id);
            UpdateCommands();
            return;
        }
        var submission = new ComposerSubmission(frozen, id);
        var cancel = submission.Cancel;
        var revoke = spoken?.Token.Register(cancel.Cancel);
        _composerSends.Add(frozen.Owner, submission);
        bool pendingAdmission = true;
        _entranceSends.Add(id);
        UpdateCommands(); RenderComposerAttachments();
        try
        {
            if (spoken is not null && draftOwner == "new-chat" && frozen.SyncPair is null && spoken.Draft.Pair.Length > 0)
            {
                _runtime.ChooseNewChatSync(draftOwner, spoken.Draft.Pair);
                frozen = frozen with { SyncPair = spoken.Draft.Pair };
            }
            var receipt = await _runtime.SendComposerInputAsync(frozen,id,configuration,cancel.Token,()=>
                Dispatcher.UIThread.Post(()=> { if (_windowClosed) return; submission.Waiting=false; UpdateCommands(); RenderComposerAttachments(); }), spoken?.Input);
            if (receipt.Run is null && !receipt.Queued) { Notice(UiText.Get("This conversation is busy.")); return; }
            if (spoken != null) _ = FollowVoiceReplyAsync(spoken.Call, receipt);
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
            if (!result.Persisted) Notice(UiText.Get("The generation could not be saved. Recovery is required."));
            else if (result.Error is not null) Notice(UiText.Detail(UiText.Get("Generation failed"), result.Error.GetType().Name));
            await ReloadAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (SyncScopeChangedException) { Notice(UiText.Get("Review sync")); }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not send message"), error.GetType().Name)); }
        finally
        {
            if (_composerSends.TryGetValue(frozen.Owner, out var active) && ReferenceEquals(active, submission)) _composerSends.Remove(frozen.Owner);
            revoke?.Dispose();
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
        if (_remoteServer != null) await _remoteServer.DisposeAsync();
        try { await _runtime.DisposeAsync(); }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Exit could not settle all writes"), error.GetType().Name)); }
        _runtime.Store.Changed -= OnStoreChanged;
        _runtime.AgentActivityChanged -= OnStoreChanged;
        _runtime.ShellConfirmation.Changed -= ShellInteractionChanged;
        _runtime.Questions.Changed -= ShellInteractionChanged;
    }
}
