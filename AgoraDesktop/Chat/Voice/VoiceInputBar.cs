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

internal sealed record VoiceSendDraft(string Owner, string Text, DraftAttachment[] Attachments, string? Model = null)
{
    public bool Matches(string owner, string? text, System.Collections.Generic.IReadOnlyList<DraftAttachment> attachments) =>
        Owner == owner && Text == (text ?? "") && DraftAttachment.MatchesSelection(Attachments, attachments);
}

internal sealed class VoiceInputBar : IDisposable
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

    private bool _voiceInputAvailable, callVisible, disposed;
    private readonly Button _voiceMicrophone;
    private Button _voiceOverlayCancel = null!, _voiceStop = null!;
    private Border? _voiceStopSquare;
    private MaterialCircularProgress? _voiceStopSpinner;
    private Grid? _voiceStopDim;
    private TextBlock? _voiceTimer;
    private ComposerLevelHistory _voiceHistory = null!;
    private RotateTransform? _voiceCancelRotation;
    private readonly SpeechLevelRecorder _voiceRecorder;
    private FrameTimer? _voiceFrame;
    private double _capsuleProgress, _capsuleFrom, _capsuleTarget;
    private long _capsuleStart;
    private double _micAlpha = 1, _micFrom = 1, _micTarget = 1;
    private long _micStart;
    private bool? _voiceStopQuiet;
    private IDisposable? _stopQuietInk, _stopLiveInk;
    private bool _voiceTranscribing, _voiceSendPending, _voiceInputStarting;
    private volatile bool _voiceFinishRequested;
    private VoiceSendDraft? _voiceSendDraft;
    private readonly Window host;
    private readonly IVoiceProfiles profiles;
    private readonly ISpeechService speech;
    private readonly VoiceDeviceSession devices;
    private readonly Func<bool> reducedMotion;
    private readonly ChatComposer ComposerHost;
    private readonly ComposerCapsuleHost VoiceCapsule;
    private readonly MaterialIcon VoiceAttachGlyph;
    private readonly Grid VoiceOverlayCapsule;
    private readonly Border ControlCapsule;
    private readonly Button AttachButton, SendButton;
    private readonly TextBox DraftInput;
    private bool ReducedMotion => reducedMotion();
    public bool Recording => devices.Current == VoiceDeviceSession.Mode.Dictation;
    public bool Starting => _voiceInputStarting;
    public bool Transcribing => _voiceTranscribing;
    public bool SendPending => _voiceSendPending;
    public event Action? Changed;
    public event Action<string>? Notice;
    public event Action<VoiceSendDraft>? Submit;

    public VoiceInputBar(Window host, IVoiceProfiles profiles, ISpeechService speech, VoiceDeviceSession devices,
        Func<bool> reducedMotion)
    {
        this.host = host;
        this.profiles = profiles;
        this.speech = speech;
        this.devices = devices;
        this.reducedMotion = reducedMotion;
        ComposerHost = host.FindControl<ChatComposer>("ComposerHost")!;
        _voiceRecorder = new(ComposerLevelHistory.CapacityFor(ComposerHost.MaxWidth));
        VoiceCapsule = host.FindControl<ComposerCapsuleHost>("VoiceCapsule")!;
        VoiceAttachGlyph = host.FindControl<MaterialIcon>("VoiceAttachGlyph")!;
        VoiceOverlayCapsule = host.FindControl<Grid>("VoiceOverlayCapsule")!;
        ControlCapsule = host.FindControl<Border>("ControlCapsule")!;
        AttachButton = host.FindControl<Button>("AttachButton")!;
        SendButton = host.FindControl<Button>("SendButton")!;
        DraftInput = host.FindControl<TextBox>("DraftInput")!;
        _voiceMicrophone = host.FindControl<Button>("VoiceMic")!;
        AutomationProperties.SetName(_voiceMicrophone, Get("Voice input"));
        _voiceMicrophone.Click += async (_, _) => await DictateAsync();
        SendButton.Transitions = new Transitions
        {
            new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
        };
        VoiceCapsule.Inset = VoiceCapsuleInset;
        BuildVoiceOverlay();
        _voiceRecorder.Advanced += () =>
        {
            if (_voiceTimer is not null) _voiceTimer.Text = FormatSpeechElapsed(_voiceRecorder.ElapsedMilliseconds);
        };
    }

    private void BuildVoiceOverlay()
    {
        var timer = new TextBlock
        {
            Text = "0:00", FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        timer.Bind(TextBlock.ForegroundProperty, host.GetResourceObservable("Muted"));
        _voiceTimer = timer;

        var history = new ComposerLevelHistory { Recorder = _voiceRecorder };
        history.Bind(ComposerLevelHistory.ForegroundProperty, host.GetResourceObservable("Primary"));
        _voiceHistory = history;

        _voiceCancelRotation = new RotateTransform();
        VoiceAttachGlyph.RenderTransformOrigin = RelativePoint.Center;
        VoiceAttachGlyph.RenderTransform = _voiceCancelRotation;

        var cancel = MaterialControls.IconButton("VoiceCancel", Get("Cancel recording"), new Border(), 32);
        cancel.Classes.Add("voiceInk");
        cancel.Bind(Button.ForegroundProperty, host.GetResourceObservable("Muted"));
        cancel.Click += (_, _) => { if (_capsuleProgress > 0.5 && Recording) devices.Stop(); };
        _voiceOverlayCancel = cancel;

        var square = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(3.5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        square.Transitions = new Transitions
        {
            new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopFadeMs) },
        };
        var spinner = new MaterialCircularProgress(18, 2, ReducedMotion) { Opacity = 0 };
        spinner.Transitions = new Transitions
        {
            new BrushTransition { Property = MaterialCircularProgress.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopFadeMs) },
        };
        var dim = new Grid { Width = 18, Height = 18 };
        dim.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(VoiceStopColorMs), Easing = MotionClock.Standard },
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
        stop.Click += (_, _) => { if (_capsuleProgress > 0.5 && Recording) _voiceFinishRequested = true; };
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
        double Measure(string text) => new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, face, _voiceTimer.FontSize, Brushes.Black).Width;
        _voiceTimer.MinWidth = Math.Ceiling(4 * "0123456789".Max(digit => Measure(digit.ToString())) + Measure(":"));
    }

    public void Present(bool ready, bool available, bool connecting, bool visible)
    {
        if (disposed) return;
        _voiceInputAvailable = available;
        callVisible = visible;
        bool active = Recording;
        bool transcribing = active && _voiceTranscribing;
        VoiceCapsule.Reserve = _voiceInputAvailable ? VoiceMicReserve : 0;
        SendButton.Margin = new Thickness(_voiceInputAvailable ? VoiceMicSendGap : VoiceCapsuleSendGap, 0, 0, 0);
        SetCapsuleTarget(active && !visible ? 1 : 0);
        SetMicTarget(_voiceInputAvailable && !visible && !active ? 1 : 0);
        _voiceMicrophone.IsEnabled = ready && !active && !visible && !connecting;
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
            _stopQuietInk = _voiceStopSquare.Bind(Border.BackgroundProperty, host.GetResourceObservable(ink));
            _stopLiveInk = _voiceStopSpinner.Bind(MaterialCircularProgress.ForegroundProperty, host.GetResourceObservable(ink));
        }
        _voiceHistory.Transcribing = transcribing;
        ApplyVoiceMotion();
    }

    internal void SetCapsuleTarget(double target)
    {
        if (_capsuleTarget == target) return;
        // A new press can reverse the closing animation before capture starts.
        if (target == 1 && !_voiceRecorder.IsRunning) _voiceRecorder.Reset();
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
        double progress = _capsuleProgress, idle = 1 - progress;
        VoiceCapsule.Progress = progress;
        ControlCapsule.Opacity = idle;
        ControlCapsule.IsHitTestVisible = progress <= 0.001;
        if (VoiceOverlayCapsule.IsVisible && progress <= 0.001 && _capsuleTarget == 0)
            _voiceRecorder.Reset();
        VoiceOverlayCapsule.IsVisible = progress > 0.001;
        if (_voiceOverlayCancel is not null) _voiceOverlayCancel.Opacity = progress;
        if (_voiceCancelRotation is not null) _voiceCancelRotation.Angle = -45 * progress;
        VoiceAttachGlyph.Opacity = progress > 0 || AttachButton.IsEnabled ? 1 : .38;
        if (_voiceHistory is not null) _voiceHistory.Alpha = progress;
        if (_voiceTimer is not null) _voiceTimer.Opacity = progress;
        _voiceMicrophone.Opacity = _micAlpha;
        _voiceMicrophone.IsVisible = _voiceInputAvailable && !callVisible && _micAlpha > 0.01;
    }

    public void FinishAndSend(string? model)
    {
        if (!Recording || Starting || Transcribing || _voiceFinishRequested) return;
        var editor = ComposerHost.Session;
        _voiceSendDraft = new(editor.Owner, DraftInput.Text ?? "", editor.Draft.Attachments.ToArray(), model);
        _voiceFinishRequested = _voiceSendPending = true;
    }

    public void ResetMeter() => _voiceRecorder.Reset();

    private static string FormatSpeechElapsed(long milliseconds)
    {
        long seconds = Math.Max(0, milliseconds / 1000);
        return $"{seconds / 60}:{seconds % 60:D2}";
    }

    private async Task DictateAsync()
    {
        var editor = ComposerHost.Session;
        if (disposed || !_voiceMicrophone.IsEffectivelyEnabled || editor?.Current != true ||
            devices.TryBegin(VoiceDeviceSession.Mode.Dictation) is not { } lease) return;
        _voiceInputStarting = true;
        _voiceTranscribing = _voiceFinishRequested = _voiceSendPending = false;
        var token = lease.Token;
        VoiceSendDraft? authorized = null;
        if (_voiceTimer is not null) _voiceTimer.Text = "0:00";
        try
        {
            Changed?.Invoke();
            await lease.Ready.WaitAsync(token);
            var input = await Task.Run(() => profiles.ReadVoice(false), token);
            token.ThrowIfCancellationRequested();
            if (!editor.Current || input is not { Enabled: true, Active: { } profile }) return;
            using var pcm = new MemoryStream();
            await CallAudio.CaptureAsync(input.InputDevice, frame =>
            {
                if (token.IsCancellationRequested) return false;
                _voiceRecorder.AddPeak(SpeechLevelRecorder.FrameLevel(frame));
                pcm.Write(frame);
                return !_voiceFinishRequested && pcm.Length < profile.MaxSeconds * VoiceAudio.Rate * 2;
            }, token, () => Dispatcher.UIThread.Post(() =>
            {
                if (disposed || !lease.Current || _voiceTranscribing) return;
                _voiceInputStarting = false;
                _voiceRecorder.Start();
                Changed?.Invoke();
            }));
            token.ThrowIfCancellationRequested();
            _voiceInputStarting = false;
            _voiceTranscribing = true;
            _voiceRecorder.Stop();
            Changed?.Invoke();
            var transcript = (await Task.Run(() => CallAudio.RecognizeAsync(speech, profile, VoiceAudio.Wave(pcm.ToArray()), token), token)).Trim();
            token.ThrowIfCancellationRequested();
            if (disposed || !lease.Current || !editor.Current) return;
            if (!VoiceTurnDetector.IsSpeech(transcript)) { Notice?.Invoke(Get("No speech recognized")); return; }
            string value = DraftInput.Text ?? "";
            int at = Math.Min(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            int end = Math.Max(DraftInput.SelectionStart, DraftInput.SelectionEnd);
            static bool Latin(char c) => c < 0x2e80 && char.IsLetterOrDigit(c);
            if (at > 0 && Latin(value[at - 1]) && Latin(transcript[0])) transcript = " " + transcript;
            string updated = value[..at] + transcript + value[end..];
            if (_voiceSendDraft is { } clicked &&
                clicked.Matches(editor.Owner, value, editor.Draft.Attachments))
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
            if (!disposed && lease.Current) Notice?.Invoke(Get("Unable to record audio"));
            return;
        }
        finally
        {
            lease.Dispose();
            _voiceInputStarting = _voiceTranscribing = _voiceSendPending = false;
            _voiceSendDraft = null;
            if (!disposed) Changed?.Invoke();
        }
        if (authorized != null && !token.IsCancellationRequested && !disposed && editor.Current)
            Submit?.Invoke(authorized);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        _voiceFrame?.Stop();
        _voiceRecorder.Reset();
        _stopQuietInk?.Dispose();
        _stopLiveInk?.Dispose();
    }
}
