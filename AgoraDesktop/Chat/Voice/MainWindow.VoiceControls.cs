using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _voiceOutputAvailable, _voiceInputAvailable;
    private Button? _voiceMicrophone, _voiceAction, _voiceCancel, _voiceFinish;
    private Border? _voiceBar;
    private readonly TextBlock _voiceStatus = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly DispatcherTimer _voiceMeterClock = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly Stopwatch _voiceElapsed = new();
    private readonly Border[] _voiceBars = new Border[18];
    private volatile float _voiceLevel;
    private CancellationTokenSource? _voiceCapture, _voiceRead, _voiceTest;
    private string? _voiceReadingId;
    private bool _voiceTranscribing, _voiceSendPending;
    private volatile bool _voiceFinishRequested;

    private void InitializeVoiceControls()
    {
        _voiceMicrophone = MaterialControls.IconButton("VoiceMic", Get("Voice input"), ChatIcon(VoiceIcons.OutlineMic, 24), 44);
        _voiceMicrophone.Click += async (_, _) => await DictateAsync();
        _voiceMicrophone.Margin = new Thickness(6, 0, -8, 0);
        Grid.SetColumn(_voiceMicrophone, 1);
        _voiceAction = MaterialControls.IconButton("VoiceAction", Get("Start voice chat"), ChatIcon(SettingsSymbols.Voice, 24), 48);
        _voiceAction.Bind(Button.BackgroundProperty, this.GetResourceObservable("Primary"));
        _voiceAction.Bind(Button.ForegroundProperty, this.GetResourceObservable("OnPrimary"));
        _voiceAction.Click += (_, _) => InterceptVoiceSend(_voiceAction);
        Grid.SetColumn(_voiceAction, 3);
        _voiceCancel = MaterialControls.IconButton("VoiceCancel", Get("Cancel recording"), ChatIcon(RoundedIcons.Clear, 22), 44);
        _voiceCancel.Click += (_, _) =>
        {
            if (_voiceCall is { } call)
            {
                call.Muted = !call.Muted;
                call.Hold = false;
                UpdateCommands();
            }
            else _voiceCapture?.Cancel();
        };
        _voiceFinish = MaterialControls.IconButton("VoiceFinish", Get("Stop and transcribe"), ChatIcon(VoiceIcons.Stop, 24), 44);
        _voiceFinish.Click += (_, _) => _voiceFinishRequested = true;
        var meter = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Height = 32 };
        for (int i = 0; i < _voiceBars.Length; i++)
        {
            var bar = new Border { Width = 3, Height = 3, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Center };
            bar.Bind(Border.BackgroundProperty, this.GetResourceObservable("Primary"));
            _voiceBars[i] = bar;
            meter.Children.Add(bar);
        }
        Grid.SetColumn(meter, 1); Grid.SetColumn(_voiceStatus, 2); Grid.SetColumn(_voiceFinish, 3);
        _voiceStatus.MaxWidth = 135;
        _voiceStatus.Margin = new Thickness(8, 0);
        _voiceBar = new Border { Name = "VoiceRecording", Height = 48, CornerRadius = new CornerRadius(24), Padding = new Thickness(4, 0),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
                Children = { _voiceCancel, meter, _voiceStatus, _voiceFinish } } };
        _voiceBar.Bind(Border.BackgroundProperty, this.GetResourceObservable("Tonal8"));
        _voiceMeterClock.Tick += (_, _) =>
        {
            for (int i = 1; i < _voiceBars.Length; i++) _voiceBars[i - 1].Height = _voiceBars[i].Height;
            _voiceBars[^1].Height = 3 + 27 * Math.Clamp((_voiceLevel + 58) / 48, 0, 1);
            _voiceStatus.Text = _voiceCall is { } call ? Get(call.Muted ? "Microphone muted" : call.Playing ? "Assistant speaking"
                : call.Waiting ? "Thinking" : "Listening") : _voiceTranscribing ? Get("Transcribing…") : _voiceElapsed.Elapsed.ToString(@"mm\:ss");
        };
        VoiceComposerHost.Children.Add(_voiceMicrophone);
        VoiceComposerHost.Children.Add(_voiceAction);
        VoiceComposerHost.Children.Add(_voiceBar);
        PropertyChanged += (_, e) =>
        {
            if ((e.Property == IsVisibleProperty && !IsVisible) || (e.Property == WindowStateProperty && WindowState == WindowState.Minimized))
                StopVoiceSession();
        };
        RefreshVoiceControls();
    }

    private void RefreshVoiceControls()
    {
        if (_voiceMicrophone is null || _windowClosed) return;
        bool wasOutput = _voiceOutputAvailable;
        _voiceOutputAvailable = _runtime.ReadVoice(true).Usable;
        _voiceInputAvailable = _runtime.ReadVoice(false).Usable;
        if (!_voiceInputAvailable) _voiceCapture?.Cancel();
        if (!_voiceOutputAvailable) _voiceRead?.Cancel();
        if (!_voiceInputAvailable || !_voiceOutputAvailable) _voiceCall?.Stop.Cancel();
        if (wasOutput != _voiceOutputAvailable) RefreshReadActions();
        UpdateCommands();
    }

    private void RefreshReadActions()
    {
        foreach (var pair in _messageActionHosts)
            if (_messageRows.TryGetValue(pair.Key, out var entry) && entry.Row.Role == StoredMessageRole.Model)
                UpdateMessageActions(pair.Value, entry.Row);
    }

    private void UpdateVoiceActions(bool ready)
    {
        if (_voiceMicrophone is null || _voiceAction is null || _voiceBar is null || _voiceFinish is null || _voiceCancel is null) return;
        var call = _voiceCall;
        bool active = _voiceCapture != null || call != null;
        bool startCall = _voiceInputAvailable && _voiceOutputAvailable && ready && _configuration != null &&
            EmptyComposer && !ShouldStop && _queued.Length == 0;
        _voiceMicrophone.IsVisible = _voiceInputAvailable && !active;
        _voiceMicrophone.IsEnabled = ready;
        ControlCapsule.IsVisible = !active;
        _voiceBar.IsVisible = active;
        _voiceFinish.IsVisible = active && call == null && !_voiceTranscribing;
        _voiceAction.IsVisible = active || startCall;
        SendButton.IsVisible = !_voiceAction.IsVisible;
        _voiceAction.IsEnabled = call != null || !_voiceTranscribing && _configuration != null && ready;
        void Glyph(Button button, string path, string label)
        {
            if (Equals(button.Tag, path)) return;
            button.Tag = path;
            button.Content = ChatIcon(path, 24);
            AutomationProperties.SetName(button, Get(label));
        }
        Glyph(_voiceCancel, call == null ? RoundedIcons.Clear : call.Muted ? VoiceIcons.MicOff : VoiceIcons.Mic,
            call == null ? "Cancel recording" : call.Muted ? "Unmute microphone" : "Mute microphone");
        Glyph(_voiceAction, call != null ? VoiceIcons.CallEnd : active ? RoundedIcons.ArrowUpward : SettingsSymbols.Voice,
            call != null ? "End voice chat" : active ? "Send" : "Start voice chat");
        if (active && !_voiceMeterClock.IsEnabled) { _voiceElapsed.Restart(); _voiceMeterClock.Start(); }
        else if (!active) { _voiceMeterClock.Stop(); _voiceLevel = -100; }
    }

    private bool InterceptVoiceSend(object? sender)
    {
        if (sender == this) return false;
        if (_voiceCall is { } call)
        {
            if (sender == _voiceAction) call.Stop.Cancel();
            return true;
        }
        if (_voiceCapture != null)
        {
            if (!_voiceTranscribing) _voiceFinishRequested = _voiceSendPending = true;
            return true;
        }
        if (sender != _voiceAction) return false;
        if (_voiceAction?.IsEnabled == true) _ = RunVoiceCallAsync();
        return true;
    }

    private void StopVoiceSession()
    {
        _voiceCall?.Stop.Cancel();
        _voiceCapture?.Cancel();
        _voiceRead?.Cancel();
        _voiceTest?.Cancel();
        _voiceMeterClock.Stop();
        _runtime.SetVoiceCall(null);
    }

    private async Task DictateAsync()
    {
        if (_voiceCapture != null || _voiceCall != null || _runtime.ReadVoice(false) is not { Enabled: true, Active: { } profile } input) return;
        _voiceRead?.Cancel();
        _voiceTranscribing = _voiceFinishRequested = _voiceSendPending = false;
        using var source = _voiceCapture = new CancellationTokenSource();
        var token = source.Token;
        long epoch = _selectionEpoch;
        bool send = false;
        UpdateCommands();
        try
        {
            using var pcm = new MemoryStream();
            await WindowsVoiceAudio.CaptureAsync(input.InputDevice, frame =>
            {
                _voiceLevel = (float)VoiceAudio.Level(frame);
                pcm.Write(frame);
                return !_voiceFinishRequested && pcm.Length < profile.MaxSeconds * VoiceAudio.Rate * 2;
            }, token);
            token.ThrowIfCancellationRequested();
            _voiceTranscribing = true;
            var initial = DraftInput.Text;
            var attachments = _composerDraft.Attachments.ToArray();
            UpdateCommands();
            var transcript = (await WindowsVoiceAudio.RecognizeAsync(_runtime, profile, VoiceAudio.Wave(pcm.ToArray()), token)).Trim();
            token.ThrowIfCancellationRequested();
            if (epoch != _selectionEpoch || _windowClosed) return;
            if (!VoiceTurnDetector.IsSpeech(transcript)) { Notice(Get("No speech recognized")); return; }
            send = _voiceSendPending && initial == DraftInput.Text && attachments.SequenceEqual(_composerDraft.Attachments);
            string value = DraftInput.Text ?? "";
            int at = Math.Min(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            int end = Math.Max(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            static bool Latin(char c) => c < 0x2e80 && char.IsLetterOrDigit(c);
            if (at > 0 && Latin(value[at - 1]) && Latin(transcript[0])) transcript = " " + transcript;
            DraftInput.Text = value[..at] + transcript + value[end..];
            DraftInput.CaretIndex = at + transcript.Length;
            DraftInput.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { Notice(Get("Unable to record audio")); }
        finally { _voiceCapture = null; _voiceTranscribing = false; UpdateCommands(); }
        if (send && SendButton.IsEnabled && !ShouldStop) SendOrStop(this, new RoutedEventArgs());
    }

    private Button ReadAloudButton(StoredMessage row)
    {
        bool active = _voiceReadingId == row.Id;
        var action = MessageButton("ReadAloud", Get(active ? "Stop reading" : "Read aloud"), active ? VoiceIcons.Stop : VoiceIcons.VolumeUp);
        action.Click += async (_, e) =>
        {
            e.Handled = true;
            if (_voiceCall != null || _voiceCapture != null) return;
            _voiceRead?.Cancel();
            if (_voiceReadingId == row.Id || _runtime.ReadVoice(true) is not { Enabled: true, Active: { } profile }) return;
            using var source = _voiceRead = new CancellationTokenSource();
            _voiceReadingId = row.Id;
            RefreshReadActions();
            try
            {
                var plain = VoiceSpeechText.Clean(StringValue(row.Payload.Element, "text"));
                int cursor = 0;
                if (!VoiceSpeechText.HasSpeech(plain)) { Notice(Get("Nothing to read aloud")); return; }
                foreach (var sentence in VoiceSpeechText.Chunks(plain, ref cursor, true, false))
                {
                    var audio = await WindowsVoiceAudio.SynthesizeAsync(_runtime, profile, sentence, source.Token);
                    await WindowsVoiceAudio.PlayAsync(audio, source.Token);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception) { Notice(Get("Unable to play speech")); }
            finally
            {
                if (_voiceRead == source)
                {
                    _voiceReadingId = null; _voiceRead = null;
                    if (!_windowClosed) RefreshReadActions();
                }
            }
        };
        return action;
    }
}
