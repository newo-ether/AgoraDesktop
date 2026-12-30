using System;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static AgoraDesktop.UiText;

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
            if (!_windowClosed && !_closingRuntime && draft.Model == _presentedModel && SendButton.IsEnabled && !ShouldStop)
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
            if (_messageActionHosts.TryGetValue(id, out var host) && _messageRows.TryGetValue(id, out var message))
                UpdateMessageActions(host, message.Row);
            return;
        }
        foreach (var pair in _messageActionHosts)
            if (_messageRows.TryGetValue(pair.Key, out var entry) && entry.Row.Role == StoredMessageRole.Model)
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
            VoiceInput.FinishAndSend(_presentedModel);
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
                !_messageRows.TryGetValue(row.Id, out var message) || message.Row.Payload.Json != row.Payload.Json) return;
            await _speechReader.ToggleAsync(row.Id, StringValue(row.Payload.Element, "text") ?? "");
        };
        return action;
    }
}
