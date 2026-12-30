using System;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class VoiceControls
{
    private readonly Window host;
    private readonly VoiceDeviceSession devices = new();
    private readonly VoiceConversation conversation;
    private readonly IVoiceProfiles profiles;
    private readonly ISpeechService speech;
    private readonly Button attachButton, sendButton;
    private readonly Action update;
    internal event Action? StopPreview;
    private bool inputAvailable, voiceEntry;

    internal VoiceConversation Conversation => conversation;
    internal VoiceCallBar CallBar { get; }
    internal VoiceInputBar Input { get; }
    internal ChatSpeechReader Reader { get; }
    internal bool OutputAvailable { get; private set; }
    internal event Action<string?>? ReadChanged;
    private bool Connecting => devices.Current == VoiceDeviceSession.Mode.Call && conversation.Call?.Connected != true;

    internal VoiceControls(Window host, IVoiceProfiles profiles, ISpeechService speech,
        VoiceConversation conversation, Func<bool> reduced,
        Action update, Action<string> notice)
    {
        this.host = host;
        this.profiles = profiles;
        this.conversation = conversation;
        this.update = update;
        this.speech = speech;
        conversation.Changed += update;
        conversation.Notice += notice;
        attachButton = host.FindControl<Button>("AttachButton")!;
        sendButton = host.FindControl<Button>("SendButton")!;
        host.FindControl<MaterialIcon>("CallEndGlyph")!.Data = StreamGeometry.Parse(VoiceIcons.CallEnd);
        CallBar = new(host, reduced);
        CallBar.Notice += notice;
        Input = new(host, profiles, speech, devices, reduced);
        Input.Changed += update;
        Input.Notice += notice;
        Input.Submit += draft => conversation.Dictate(draft, sendButton.IsEnabled);
        Reader = new(profiles, speech, devices);
        Reader.Notice += notice;
        Reader.Changed += id => ReadChanged?.Invoke(id);
        host.PropertyChanged += VisibilityChanged;
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if ((e.Property == Window.IsVisibleProperty && !host.IsVisible) ||
            (e.Property == Window.WindowStateProperty && host.WindowState == WindowState.Minimized))
            Stop();
    }

    internal void Refresh()
    {
        bool wasOutput = OutputAvailable;
        OutputAvailable = profiles.ReadVoice(true).Usable;
        inputAvailable = profiles.ReadVoice(false).Usable;
        if (devices.Current switch
        {
            VoiceDeviceSession.Mode.Dictation => !inputAvailable,
            VoiceDeviceSession.Mode.Reading => !OutputAvailable,
            VoiceDeviceSession.Mode.Call => !inputAvailable || !OutputAvailable,
            _ => false
        }) Stop();
        if (wasOutput != OutputAvailable) ReadChanged?.Invoke(null);
        update();
    }

    // Single send/voice action button, following ComposerSendButton: the icon is BUSY, STOP,
    // VOICE or SEND; while a capture owns the composer it carries the voice action instead.
    internal SendButtonState Resolve(ChatComposer.Actions actions, bool configured, bool empty, bool queued)
    {
        var (busy, waiting, stop, enabled, ready) = actions;
        if (Connecting)
        {
            voiceEntry = false;
            return new(false, ComposerGlyph.Busy, "Start voice chat");
        }
        if (conversation.Call != null)
        {
            voiceEntry = false;
            return new(true, ComposerGlyph.CallEnd, "End voice chat");
        }
        if (Input.Recording)
        {
            voiceEntry = false;
            bool transcribing = Input.Transcribing;
            bool sendPending = transcribing && Input.SendPending;
            bool actionable = !Input.Starting && !transcribing && ready && configured;
            return new(actionable, sendPending ? ComposerGlyph.Busy : ComposerGlyph.Send, "Send");
        }
        bool voiceChat = inputAvailable && OutputAvailable && ready && configured &&
            empty && !stop && !queued;
        voiceEntry = voiceChat;
        if (voiceChat) return new(true, ComposerGlyph.Voice, "Start voice chat");
        return new(enabled, busy ? ComposerGlyph.Busy : stop ? ComposerGlyph.Stop : ComposerGlyph.Send,
            waiting ? "Cancel" : stop ? "Stop" : "Send");
    }

    internal void Present(bool ready, bool expanded, Action collapse)
    {
        var call = conversation.Call is { Connected: true, Stopped: false } live ? live : null;
        if (call != null && expanded) collapse();
        Input.Present(ready, inputAvailable, Connecting, call != null);
        CallBar.Present(call, attachButton.IsEnabled);
    }

    internal bool Intercept(object? sender, string? model)
    {
        if (sender == host) return false;
        if (Connecting || Input.Starting) return true;
        if (conversation.Call is { } call)
        {
            if (sender == sendButton) call.End();
            return true;
        }
        if (Input.Recording)
        {
            Input.FinishAndSend(model);
            return true;
        }
        if (sender != sendButton || !voiceEntry) return false;
        if (sendButton.IsEnabled) _ = conversation.StartAsync(devices, CallBar.Spectrum, profiles, speech);
        return true;
    }

    internal void Stop()
    {
        devices.Stop();
        conversation.Call?.End();
        StopPreview?.Invoke();
        Input.ResetMeter();
        CallBar.Present(null, false);
        conversation.ClearSuppression();
    }

    internal Task CloseAsync(Action<Action> release)
    {
        host.PropertyChanged -= VisibilityChanged;
        release(Stop);
        var audio = devices.CloseAsync();
        release(CallBar.Dispose);
        release(Input.Dispose);
        return audio;
    }
}
