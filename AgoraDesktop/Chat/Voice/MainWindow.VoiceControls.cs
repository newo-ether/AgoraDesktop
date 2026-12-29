using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal enum ComposerGlyph { Busy, Stop, Voice, Send, CallEnd }

internal readonly record struct SendButtonState(bool Actionable, ComposerGlyph Glyph, string Action);

public partial class MainWindow
{
    private const int VoiceCapsuleMotionMs = 260;
    private const int VoiceMicFadeMs = 160;
    private const int VoiceStopFadeMs = 200;
    private const int VoiceStopColorMs = 400;
    // Compose ComposerControlGroup metrics: mic slot 48 + 8 air; the stretched capsule stops
    // 12 (14 - 2) short of the group so its gap to send stays 14 while send never shifts.
    private const double VoiceCapsuleInset = 12;
    private const double VoiceMicSendGap = 2;
    private const double VoiceCapsuleSendGap = 14;
    private const double VoiceMicReserve = 56;

    private bool _voiceOutputAvailable, _voiceInputAvailable;
    private Button? _voiceMicrophone, _voiceOverlayCancel, _voiceStop;
    private Border? _voiceStopSquare;
    private WebCircularProgress? _voiceStopSpinner;
    private Grid? _voiceStopDim;
    private TextBlock? _voiceTimer;
    private ComposerLevelHistory? _voiceHistory;
    private RotateTransform? _voiceCancelRotation;
    private readonly DispatcherTimer _voiceMeterClock = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly SpeechLevelRecorder _voiceRecorder = new();
    private FrameTimer? _voiceFrame;
    private double _capsuleProgress, _capsuleFrom, _capsuleTarget;
    private long _capsuleStart;
    private double _micAlpha = 1, _micFrom = 1, _micTarget = 1;
    private long _micStart;
    private bool _voiceChatEntry;
    private bool? _voiceStopQuiet;
    private IDisposable? _stopQuietInk, _stopLiveInk;
    private CancellationTokenSource? _voiceCapture, _voiceRead;
    private string? _voiceReadingId;
    private bool _voiceTranscribing, _voiceSendPending, _voiceInputStarting, _voiceReadingLoading;
    private volatile bool _voiceFinishRequested;
    private VoiceSendDraft? _voiceSendDraft;

    internal sealed record VoiceSendDraft(string Owner, string Text, DraftAttachment[] Attachments, string? Model = null)
    {
        public bool Matches(string owner, string? text, System.Collections.Generic.IReadOnlyList<DraftAttachment> attachments) =>
            Owner == owner && Text == (text ?? "") && DraftAttachment.MatchesSelection(Attachments, attachments);
    }

    private void InitializeVoiceControls()
    {
        _voiceMicrophone = VoiceMic;
        AutomationProperties.SetName(_voiceMicrophone, Get("Voice input"));
        _voiceMicrophone.Click += async (_, _) => await DictateAsync();
        SendButton.Transitions = new Transitions
        {
            new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
        };
        CallEndGlyph.Data = StreamGeometry.Parse(VoiceIcons.CallEnd);
        VoiceCapsule.Inset = VoiceCapsuleInset;
        BuildVoiceOverlay();
        BuildVoiceCallBar();
        _voiceRecorder.Advanced += () =>
        {
            if (_voiceTimer is not null) _voiceTimer.Text = FormatSpeechElapsed(_voiceRecorder.ElapsedMilliseconds);
        };
        PropertyChanged += (_, e) =>
        {
            if ((e.Property == IsVisibleProperty && !IsVisible) || (e.Property == WindowStateProperty && WindowState == WindowState.Minimized))
                StopVoiceSession();
        };
        RefreshVoiceControls();
    }

    private void BuildVoiceOverlay()
    {
        var timer = new TextBlock
        {
            Text = "0:00", FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        timer.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        _voiceTimer = timer;

        var history = new ComposerLevelHistory { Recorder = _voiceRecorder };
        history.Bind(ComposerLevelHistory.ForegroundProperty, this.GetResourceObservable("Primary"));
        _voiceHistory = history;

        _voiceCancelRotation = new RotateTransform();
        VoiceAttachGlyph.RenderTransformOrigin = RelativePoint.Center;
        VoiceAttachGlyph.RenderTransform = _voiceCancelRotation;

        var cancel = MaterialControls.IconButton("VoiceCancel", Get("Cancel recording"), new Border(), 32);
        cancel.Classes.Add("voiceInk");
        cancel.Bind(Button.ForegroundProperty, this.GetResourceObservable("Muted"));
        cancel.Click += (_, _) => { if (_capsuleProgress > 0.5) _voiceCapture?.Cancel(); };
        _voiceOverlayCancel = cancel;

        var square = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(3.5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        square.Transitions = new Transitions
        {
            new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopFadeMs) },
        };
        var spinner = new WebCircularProgress(18, 2, ReducedMotion) { Opacity = 0 };
        spinner.Transitions = new Transitions
        {
            new BrushTransition { Property = WebCircularProgress.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopFadeMs) },
        };
        var dim = new Grid { Width = 18, Height = 18 };
        dim.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
        };
        dim.Children.Add(square);
        dim.Children.Add(spinner);
        _voiceStopSquare = square;
        _voiceStopSpinner = spinner;
        _voiceStopDim = dim;

        var stop = MaterialControls.IconButton("VoiceStop", Get("Stop and transcribe"), dim, 32);
        stop.Classes.Add("voiceInk");
        stop.HorizontalAlignment = HorizontalAlignment.Right;
        stop.VerticalAlignment = VerticalAlignment.Center;
        stop.Margin = new Thickness(0, 0, 8, 0);
        stop.Click += (_, _) => { if (_capsuleProgress > 0.5) _voiceFinishRequested = true; };
        _voiceStop = stop;

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("32,8,*,8,Auto,4"),
            Margin = new Thickness(8, 0, 52, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(cancel);
        Grid.SetColumn(history, 2);
        row.Children.Add(history);
        Grid.SetColumn(timer, 4);
        row.Children.Add(timer);
        VoiceOverlayCapsule.Children.Add(row);
        VoiceOverlayCapsule.Children.Add(stop);
        VoiceCapsule.AttachedToVisualTree += (_, _) => MeasureVoiceTimer();
    }

    // The bars are anchored to the history's right edge, so the timer must not change width as
    // its digits change. Tabular figures are unavailable, so reserve the widest two-digit minute.
    private void MeasureVoiceTimer()
    {
        if (_voiceTimer is null || _voiceTimer.MinWidth > 0) return;
        var face = new Typeface(_voiceTimer.FontFamily ?? FontFamily.Default, _voiceTimer.FontStyle, _voiceTimer.FontWeight);
        var text = new FormattedText("00:00", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, _voiceTimer.FontSize, Brushes.Black);
        _voiceTimer.MinWidth = Math.Ceiling(text.Width);
    }

    private void RefreshVoiceControls()
    {
        if (_voiceMicrophone is null || _windowClosed) return;
        bool wasOutput = _voiceOutputAvailable;
        _voiceOutputAvailable = _runtime.ReadVoice(true).Usable;
        _voiceInputAvailable = _runtime.ReadVoice(false).Usable;
        if (!_voiceInputAvailable) _voiceCapture?.Cancel();
        if (!_voiceOutputAvailable) _voiceRead?.Cancel();
        if (!_voiceInputAvailable || !_voiceOutputAvailable) { _voiceConnecting?.Cancel(); _voiceCall?.Stop.Cancel(); }
        if (wasOutput != _voiceOutputAvailable) RefreshReadActions();
        UpdateCommands();
    }

    private void RefreshReadActions(string? id = null)
    {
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
        if (_voiceConnecting != null)
        {
            _voiceChatEntry = false;
            return new(false, ComposerGlyph.Busy, "Start voice chat");
        }
        if (_voiceCall != null)
        {
            _voiceChatEntry = false;
            return new(true, ComposerGlyph.CallEnd, "End voice chat");
        }
        if (_voiceCapture != null)
        {
            _voiceChatEntry = false;
            bool transcribing = _voiceTranscribing;
            bool sendPending = transcribing && _voiceSendPending;
            bool actionable = !_voiceInputStarting && !transcribing && ready && _configuration is not null;
            return new(actionable, sendPending ? ComposerGlyph.Busy : ComposerGlyph.Send, "Send");
        }
        bool voiceChat = _voiceInputAvailable && _voiceOutputAvailable && ready && _configuration is not null &&
            ComposerHost.Empty && !stop && !QueueHost.HasItems;
        _voiceChatEntry = voiceChat;
        if (voiceChat) return new(true, ComposerGlyph.Voice, "Start voice chat");
        return new(enabled, busy ? ComposerGlyph.Busy : stop ? ComposerGlyph.Stop : ComposerGlyph.Send,
            waiting ? "Cancel" : stop ? "Stop" : "Send");
    }

    private void UpdateVoiceActions(bool ready, SendButtonState send)
    {
        if (_voiceMicrophone is null || _voiceOverlayCancel is null || _voiceStop is null ||
            _voiceHistory is null || _voiceTimer is null) return;
        var call = _voiceConnecting == null ? _voiceCall : null;
        bool active = _voiceCapture != null;
        bool transcribing = active && _voiceTranscribing;
        VoiceCapsule.Reserve = _voiceInputAvailable ? VoiceMicReserve : 0;
        SendButton.Margin = new Thickness(_voiceInputAvailable ? VoiceMicSendGap : VoiceCapsuleSendGap, 0, 0, 0);
        SetCapsuleTarget(active && call == null ? 1 : 0);
        SetMicTarget(_voiceInputAvailable && call == null && !active ? 1 : 0);
        _voiceMicrophone.IsEnabled = ready && !active && call == null && _voiceConnecting == null;
        UpdateVoiceBar(call);
        // Stop spins while the transcript is being made, dims while a send from the composer is
        // in flight, and stays solid while merely recording.
        bool stopLoading = _voiceInputStarting || transcribing && !_voiceSendPending;
        _voiceStop.IsEnabled = !_voiceInputStarting && !transcribing;
        _voiceStopDim!.Opacity = transcribing && _voiceSendPending ? 0.38 : 1;
        _voiceStopSquare!.Opacity = stopLoading ? 0 : 1;
        _voiceStopSpinner!.Opacity = stopLoading ? 1 : 0;
        if (_voiceStopQuiet != transcribing)
        {
            _voiceStopQuiet = transcribing;
            string ink = transcribing ? "Muted" : "OnSurface";
            _stopQuietInk?.Dispose(); _stopLiveInk?.Dispose();
            _stopQuietInk = _voiceStopSquare.Bind(Border.BackgroundProperty, this.GetResourceObservable(ink));
            _stopLiveInk = _voiceStopSpinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable(ink));
        }
        _voiceHistory.Transcribing = transcribing;
        ApplyVoiceMotion();
    }

    internal void SetCapsuleTarget(double target)
    {
        if (_capsuleTarget == target) return;
        _capsuleTarget = target;
        if (ReducedMotion)
        {
            _capsuleProgress = target;
            ApplyVoiceMotion();
            return;
        }
        _capsuleFrom = _capsuleProgress;
        _capsuleStart = Stopwatch.GetTimestamp();
        StartVoiceFrame();
    }

    private void SetMicTarget(double target)
    {
        if (_micTarget == target) return;
        _micTarget = target;
        if (ReducedMotion)
        {
            _micAlpha = target;
            ApplyVoiceMotion();
            return;
        }
        _micFrom = _micAlpha;
        _micStart = Stopwatch.GetTimestamp();
        StartVoiceFrame();
    }

    private void StartVoiceFrame()
    {
        _voiceFrame ??= new FrameTimer(VoiceCapsule, VoiceMotionTick);
        _voiceFrame.Start();
    }

    private void VoiceMotionTick()
    {
        long now = Stopwatch.GetTimestamp();
        double ms = (now - _capsuleStart) * 1000.0 / Stopwatch.Frequency;
        bool animating = false;
        if (_capsuleProgress != _capsuleTarget)
        {
            double t = Math.Clamp(ms / VoiceCapsuleMotionMs, 0, 1);
            _capsuleProgress = t >= 1 ? _capsuleTarget : _capsuleFrom + (_capsuleTarget - _capsuleFrom) * MotionClock.Standard.Ease(t);
            animating |= t < 1;
        }
        if (_micAlpha != _micTarget)
        {
            double t = Math.Clamp((now - _micStart) * 1000.0 / Stopwatch.Frequency / VoiceMicFadeMs, 0, 1);
            _micAlpha = t >= 1 ? _micTarget : _micFrom + (_micTarget - _micFrom) * MotionClock.Standard.Ease(t);
            animating |= t < 1;
        }
        ApplyVoiceMotion();
        if (!animating) _voiceFrame?.Stop();
    }

    private void ApplyVoiceMotion()
    {
        if (_voiceMicrophone is null) return;
        double progress = _capsuleProgress, idle = 1 - progress;
        VoiceCapsule.Progress = progress;
        ControlCapsule.Opacity = idle;
        ControlCapsule.IsHitTestVisible = progress <= 0.001;
        VoiceOverlayCapsule.IsVisible = progress > 0.001;
        if (_voiceOverlayCancel is not null) _voiceOverlayCancel.Opacity = progress;
        if (_voiceCancelRotation is not null) _voiceCancelRotation.Angle = -45 * progress;
        VoiceAttachGlyph.Opacity = progress > 0 || AttachButton.IsEnabled ? 1 : .38;
        if (_voiceHistory is not null) _voiceHistory.Alpha = progress;
        if (_voiceTimer is not null) _voiceTimer.Opacity = progress;
        _voiceMicrophone.Opacity = _micAlpha;
        _voiceMicrophone.IsVisible = _voiceInputAvailable && (_voiceCall == null || _voiceConnecting != null) && _micAlpha > 0.01;
    }

    private bool InterceptVoiceSend(object? sender)
    {
        if (sender == this) return false;
        if (_voiceConnecting != null || _voiceInputStarting) return true;
        if (_voiceCall is { } call)
        {
            if (sender == SendButton) call.Stop.Cancel();
            return true;
        }
        if (_voiceCapture != null)
        {
            if (!_voiceTranscribing && !_voiceFinishRequested)
            {
                // The click authorizes only the draft and ordered selection visible at that moment.
                _voiceSendDraft = new(ComposerHost.Session.Owner, DraftInput.Text ?? "", ComposerHost.Session.Draft.Attachments.ToArray(), _presentedModel);
                _voiceFinishRequested = _voiceSendPending = true;
            }
            return true;
        }
        if (sender != SendButton || !_voiceChatEntry) return false;
        if (SendButton.IsEnabled) _ = RunVoiceCallAsync();
        return true;
    }

    private void StopVoiceSession()
    {
        StopVoiceVision();
        _voiceConnecting?.Cancel();
        _voiceCall?.Stop.Cancel();
        _voiceCapture?.Cancel();
        _voiceRead?.Cancel();
        _voiceSettings?.StopPreview();
        _voiceMeterClock.Stop();
        _voiceRecorder.Reset();
        _runtime.SetVoiceCall(null);
    }

    private static string FormatSpeechElapsed(long milliseconds)
    {
        long seconds = Math.Max(0, milliseconds / 1000);
        return $"{seconds / 60}:{seconds % 60:D2}";
    }

    private async Task DictateAsync()
    {
        if (_voiceCapture != null || _voiceCall != null || _voiceConnecting != null) return;
        _voiceInputStarting = true;
        _voiceRead?.Cancel();
        _voiceTranscribing = _voiceFinishRequested = _voiceSendPending = false;
        using var source = _voiceCapture = new CancellationTokenSource();
        var token = source.Token;
        long epoch = _selectionEpoch;
        var editor = ComposerHost.Session;
        VoiceSendDraft? authorized = null;
        if (_voiceTimer is not null) _voiceTimer.Text = "0:00";
        UpdateCommands();
        try
        {
            var input = await Task.Run(() => _runtime.ReadVoice(false), token);
            token.ThrowIfCancellationRequested();
            if (input is not { Enabled: true, Active: { } profile }) return;
            using var pcm = new MemoryStream();
            await CallAudio.CaptureAsync(input.InputDevice, frame =>
            {
                _voiceRecorder.AddPeak(SpeechLevelRecorder.FrameLevel(frame));
                pcm.Write(frame);
                return !_voiceFinishRequested && pcm.Length < profile.MaxSeconds * VoiceAudio.Rate * 2;
            }, token, () => Dispatcher.UIThread.Post(() =>
            {
                if (_windowClosed || _voiceCapture != source || token.IsCancellationRequested || _voiceTranscribing) return;
                _voiceInputStarting = false;
                _voiceRecorder.Start();
                UpdateCommands();
            }));
            token.ThrowIfCancellationRequested();
            _voiceInputStarting = false;
            _voiceTranscribing = true;
            _voiceRecorder.Stop();
            UpdateCommands();
            var transcript = (await Task.Run(() => CallAudio.RecognizeAsync(_runtime, profile, VoiceAudio.Wave(pcm.ToArray()), token), token)).Trim();
            token.ThrowIfCancellationRequested();
            if (epoch != _selectionEpoch || _windowClosed || !editor.Current) return;
            if (!VoiceTurnDetector.IsSpeech(transcript)) { Notice(Get("No speech recognized")); return; }
            string value = DraftInput.Text ?? "";
            int at = Math.Min(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            int end = Math.Max(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            static bool Latin(char c) => c < 0x2e80 && char.IsLetterOrDigit(c);
            if (at > 0 && Latin(value[at - 1]) && Latin(transcript[0])) transcript = " " + transcript;
            string updated = value[..at] + transcript + value[end..];
            if (_voiceSendDraft is { } clicked && clicked.Model == _presentedModel &&
                clicked.Matches(ComposerHost.Session.Owner, value, ComposerHost.Session.Draft.Attachments))
                authorized = clicked with { Text = updated };
            DraftInput.Text = updated;
            DraftInput.CaretIndex = at + transcript.Length;
            DraftInput.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _voiceRecorder.Reset();
        }
        catch (Exception)
        {
            _voiceRecorder.Reset();
            Notice(Get("Unable to record audio"));
            return;
        }
        finally { _voiceInputStarting = false; _voiceCapture = null; _voiceSendDraft = null; _voiceTranscribing = false; _voiceSendPending = false; UpdateCommands(); }
        if (authorized != null && !token.IsCancellationRequested && SendButton.IsEnabled && !ShouldStop)
            await SubmitComposerAsync(dictation: authorized);
    }

    private Button ReadAloudButton(StoredMessage row)
    {
        bool active = _voiceReadingId == row.Id;
        var action = MessageButton("ReadAloud", Get(active ? "Stop reading" : "Read aloud"), active ? RoundedIcons.StopCircle : VoiceIcons.VolumeUp);
        if (active)
        {
            action.Bind(ForegroundProperty, action.GetResourceObservable("Primary"));
            if (_voiceReadingLoading)
            {
                var spinner = new WebCircularProgress(16, 2, ReducedMotion);
                spinner.Bind(WebCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
                action.Content = spinner;
            }
        }
        action.Click += async (_, e) =>
        {
            e.Handled = true;
            if (_voiceCall != null || _voiceConnecting != null || _voiceCapture != null) return;
            _voiceRead?.Cancel();
            if (_voiceReadingId == row.Id) return;
            var previous = _voiceReadingId;
            using var source = _voiceRead = new CancellationTokenSource();
            _voiceReadingId = row.Id;
            _voiceReadingLoading = true;
            if (previous != null) RefreshReadActions(previous);
            RefreshReadActions(row.Id);
            try
            {
                var token = source.Token;
                await Task.Run(async () =>
                {
                    if (_runtime.ReadVoice(true) is not { Enabled: true, Active: { } profile }) return;
                    var plain = VoiceSpeechText.Clean(StringValue(row.Payload.Element, "text"));
                    token.ThrowIfCancellationRequested();
                    int cursor = 0;
                    if (!VoiceSpeechText.HasSpeech(plain))
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => { if (!token.IsCancellationRequested) Notice(Get("Nothing to read aloud")); });
                        return;
                    }
                    bool first = true;
                    foreach (var sentence in VoiceSpeechText.Chunks(plain, ref cursor, true, false))
                    {
                        token.ThrowIfCancellationRequested();
                        await CallAudio.SpeakAsync(_runtime, profile, sentence, Task.CompletedTask, () =>
                        {
                            if (!first) return;
                            first = false;
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (_windowClosed || _voiceRead != source || token.IsCancellationRequested) return;
                                _voiceReadingLoading = false;
                                RefreshReadActions(row.Id);
                            });
                        }, null, null, token);
                    }
                }, token);
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception) { Notice(Get("Unable to play speech")); }
            finally
            {
                if (_voiceRead == source)
                {
                    _voiceReadingId = null; _voiceRead = null;
                    _voiceReadingLoading = false;
                    if (!_windowClosed) RefreshReadActions(row.Id);
                }
            }
        };
        return action;
    }
}
