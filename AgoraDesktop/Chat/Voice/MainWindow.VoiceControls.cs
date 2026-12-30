using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static AgoraDesktop.UiText;

using static AgoraDesktop.MessageFields;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly VoiceDeviceSession _voiceDevices = new();
    private ChatSpeechReader _speechReader = null!;
    internal VoiceCallBar CallBar { get; private set; } = null!;
    internal VoiceInputBar VoiceInput { get; private set; } = null!;
    private bool _voiceOutputAvailable, _voiceInputAvailable, _voiceChatEntry;
    private bool VoiceConnecting => _voiceDevices.Current == VoiceDeviceSession.Mode.Call && _voiceCall?.Connected != true;

    private void InitializeVoiceControls()
    {
        CallEndGlyph.Data = StreamGeometry.Parse(VoiceIcons.CallEnd);
        CallBar = new(this, () => ReducedMotion);
        CallBar.Attach += ShowAttachmentMenu;
        CallBar.Menu += (button, items) => OpenMessageMenu(button, items, above: true);
        CallBar.Notice += Notice;
        VoiceInput = new(this, _runtime, _runtime, _voiceDevices, () => ReducedMotion);
        VoiceInput.Changed += UpdateCommands;
        VoiceInput.Notice += Notice;
        VoiceInput.Submit += draft =>
        {
            if (!_windowClosed && !_closingRuntime && draft.Model == _models.Presented && SendButton.IsEnabled && !ShouldStop)
                _ = SubmitComposerAsync(dictation: draft);
        };
        _speechReader = new(_runtime, _runtime, _voiceDevices);
        _speechReader.Notice += Notice;
        _speechReader.Changed += RefreshReadActions;
        PropertyChanged += (_, e) =>
        {
            if ((e.Property == IsVisibleProperty && !IsVisible) || (e.Property == WindowStateProperty && WindowState == WindowState.Minimized))
                StopVoiceSession();
        };
        RefreshVoiceControls();
    }

    private void RefreshVoiceControls()
    {
        if (VoiceInput is null || _windowClosed) return;
        bool wasOutput = _voiceOutputAvailable;
        _voiceOutputAvailable = _runtime.ReadVoice(true).Usable;
        _voiceInputAvailable = _runtime.ReadVoice(false).Usable;
        if (_voiceDevices.Current switch
        {
            VoiceDeviceSession.Mode.Dictation => !_voiceInputAvailable,
            VoiceDeviceSession.Mode.Reading => !_voiceOutputAvailable,
            VoiceDeviceSession.Mode.Call => !_voiceInputAvailable || !_voiceOutputAvailable,
            _ => false
        }) StopVoiceSession();
        if (wasOutput != _voiceOutputAvailable) RefreshReadActions();
        UpdateCommands();
    }

    private void RefreshReadActions(string? id = null)
    {
        if (_windowClosed || _closingRuntime) return;
        if (id != null)
        {
            if (_mounted.ActionHosts.TryGetValue(id, out var host) && _mounted.Rows.TryGetValue(id, out var message))
                UpdateMessageActions(host, message.Row);
            return;
        }
        foreach (var pair in _mounted.ActionHosts)
            if (_mounted.Rows.TryGetValue(pair.Key, out var entry) && entry.Row.Role == StoredMessageRole.Model)
                UpdateMessageActions(pair.Value, entry.Row);
    }

    // Single send/voice action button, following ComposerSendButton: the icon is BUSY, STOP,
    // VOICE or SEND; while a capture owns the composer it carries the voice action instead.
    private SendButtonState ResolveSendButton(ChatComposer.Actions actions)
    {
        var (busy, waiting, stop, enabled, ready) = actions;
        if (VoiceConnecting)
        {
            _voiceChatEntry = false;
            return new(false, ComposerGlyph.Busy, "Start voice chat");
        }
        if (_voiceCall != null)
        {
            _voiceChatEntry = false;
            return new(true, ComposerGlyph.CallEnd, "End voice chat");
        }
        if (VoiceInput.Recording)
        {
            _voiceChatEntry = false;
            bool transcribing = VoiceInput.Transcribing;
            bool sendPending = transcribing && VoiceInput.SendPending;
            bool actionable = !VoiceInput.Starting && !transcribing && ready && _configuration is not null;
            return new(actionable, sendPending ? ComposerGlyph.Busy : ComposerGlyph.Send, "Send");
        }
        bool voiceChat = _voiceInputAvailable && _voiceOutputAvailable && ready && _configuration is not null &&
            ComposerHost.Empty && !stop && !QueueHost.HasItems;
        _voiceChatEntry = voiceChat;
        if (voiceChat) return new(true, ComposerGlyph.Voice, "Start voice chat");
        return new(enabled, busy ? ComposerGlyph.Busy : stop ? ComposerGlyph.Stop : ComposerGlyph.Send,
            waiting ? "Cancel" : stop ? "Stop" : "Send");
    }

    private void UpdateVoiceActions(bool ready)
    {
        if (VoiceInput == null || _closingRuntime) return;
        var call = _voiceCall is { Connected: true, Stopped: false } live ? live : null;
        if (call != null && _composerExpanded) SetComposerExpanded(false);
        VoiceInput.Present(ready, _voiceInputAvailable, VoiceConnecting, call != null);
        CallBar.Present(call, AttachButton.IsEnabled);
    }

    private bool InterceptVoiceSend(object? sender)
    {
        if (sender == this) return false;
        if (VoiceConnecting || VoiceInput.Starting) return true;
        if (_voiceCall is { } call)
        {
            if (sender == SendButton) call.End();
            return true;
        }
        if (VoiceInput.Recording)
        {
            VoiceInput.FinishAndSend(_models.Presented);
            return true;
        }
        if (sender != SendButton || !_voiceChatEntry) return false;
        if (SendButton.IsEnabled) _ = RunVoiceCallAsync();
        return true;
    }

    private void StopVoiceSession()
    {
        _voiceDevices.Stop();
        _voiceCall?.End();
        _voiceSettings?.StopPreview();
        VoiceInput.ResetMeter();
        CallBar.Present(null, false);
        _runtime.SetVoiceCall(null);
    }

    private Button ReadAloudButton(StoredMessage row)
    {
        bool active = _speechReader.MessageId == row.Id;
        var action = MessageButton("ReadAloud", Get(active ? "Stop reading" : "Read aloud"), active ? RoundedIcons.StopCircle : VoiceIcons.VolumeUp);
        if (active)
        {
            action.Bind(ForegroundProperty, action.GetResourceObservable("Primary"));
            if (_speechReader.Loading)
            {
                var spinner = new MaterialCircularProgress(16, 2, ReducedMotion);
                spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
                action.Content = spinner;
            }
        }
        var epoch = _selectionEpoch;
        action.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!CurrentPage(row.ConversationId, epoch) || !action.IsEffectivelyEnabled ||
                !_mounted.Rows.TryGetValue(row.Id, out var message) || message.Row.Payload.Json != row.Payload.Json) return;
            await _speechReader.ToggleAsync(row.Id, StringValue(row.Payload.Element, "text") ?? "");
        };
        return action;
    }

    private VoiceCall? _voiceCall;

    private async Task RunVoiceCallAsync()
    {
        if (_windowClosed || _closingRuntime || ComposerLocked || !ComposerHost.Empty ||
            _graph?.Runs.Any(r => r.IsLive) == true || QueueHost.HasItems || _configuration == null ||
            _voiceDevices.TryBegin(VoiceDeviceSession.Mode.Call) is not { } lease) return;
        var editor = ComposerHost.Session;
        var token = lease.Token;
        try
        {
            UpdateCommands();
            await lease.Ready.WaitAsync(token);
            var (stt, tts, preferences) = await Task.Run(() =>
                (_runtime.ReadVoice(false), _runtime.ReadVoice(true), _runtime.ReadVoiceCall()), token);
            if (!lease.Current || !editor.Current || _windowClosed || _closingRuntime || !ComposerHost.Empty ||
                _configuration == null || _graph?.Runs.Any(r => r.IsLive) == true || QueueHost.HasItems ||
                stt is not { Enabled: true, Active: { } input } || tts is not { Enabled: true, Active: { } output }) return;
            var call = _voiceCall = new VoiceCall(input, output, preferences, _runtime, FillerAudio, CallBar.Spectrum, token);
            call.Changed += UpdateCommands;
            call.Notice += Notice;
            call.SpeechStarted += () => call.Draft = SnapshotVoiceDraft();
            call.Transcript += (draft, text, interrupted, ct) => _ = VoiceTurnAsync(call, draft, text, interrupted, ct);
            _runtime.SetVoiceCall(_conversationId);
            _notifications?.Clear(_conversationId);
            await call.CaptureAsync(DesktopPlatform.Current.Audio, stt.InputDevice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (lease.Current && !_windowClosed) Notice(Get("Unable to record audio")); }
        finally
        {
            _voiceCall = null;
            lease.Dispose();
            _runtime.SetVoiceCall(null);
            if (!_windowClosed && !_closingRuntime) UpdateCommands();
        }
    }

    private VoiceDraft? SnapshotVoiceDraft() =>
        string.IsNullOrWhiteSpace(DraftInput.Text) && !ComposerLocked && !QueueHost.HasItems
            ? new(ComposerHost.Session, ComposerHost.Session.Draft.Attachments.ToArray(),
                ComposerHost.Session.Owner == "new-chat" ? ComposerHost.Session.Policy.Choice(ComposerHost.Session.Draft) : "", _models.Presented)
            : null;

    private bool VoiceDraftMatches(VoiceCall call, VoiceDraft draft, CancellationToken token) =>
        !token.IsCancellationRequested && _voiceCall == call && !call.Muted && !_windowClosed && !_closingRuntime &&
        ComposerHost.Session == draft.Editor && draft.Editor.Current && _models.Presented == draft.Model &&
        !ConversationSwitching && !_models.Selecting && !_loadingConversation && _configuration != null &&
        !QueueHost.HasItems && string.IsNullOrWhiteSpace(DraftInput.Text) &&
        (ComposerHost.Session.Owner != "new-chat" || ComposerHost.Session.Policy.Choice(ComposerHost.Session.Draft) == draft.Pair) &&
        DraftAttachment.MatchesSelection(draft.Attachments, draft.Editor.Draft.Attachments);

    private bool VoiceDraftMatches(SpokenSubmission spoken, FrozenComposerInput frozen) =>
        VoiceDraftMatches(spoken.Call, spoken.Draft, spoken.Token) && string.IsNullOrWhiteSpace(frozen.Text) &&
        DraftAttachment.MatchesSelection(spoken.Draft.Attachments, frozen.Attachments) &&
        (frozen.SyncPair == null || spoken.Draft.Pair == frozen.SyncPair);

    private async Task VoiceTurnAsync(VoiceCall call, VoiceDraft draft, string transcript, bool interrupted, CancellationToken token)
    {
        try
        {
            if (!VoiceDraftMatches(call, draft, token)) return;
            var intent = interrupted ? VoiceTurnDetector.Classify(transcript) : VoiceInterruption.Send;
            if (intent == VoiceInterruption.Resume) return;
            call.Interrupt();
            if (intent == VoiceInterruption.Stop) return;
            if (_graph?.Runs.FirstOrDefault(r => r.IsLive) is { } live)
            {
                await QueueHost.Observe(_runtime, _conversationId).StopAsync(live.Id);
                if (!VoiceDraftMatches(call, draft, token)) return;
                await ReloadAsync();
            }
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            byte[]? jpeg = await call.Vision.SnapshotAsync(token);
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            _runtime.SetVoiceCall(_conversationId, interrupted ? "interrupted" : null);
            await SubmitComposerAsync(new SpokenSubmission(call, draft, new VoiceTurnInput(transcript, jpeg), token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to record audio")); }
    }
}
