using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly VoiceSpectrum _spectrum = new() { Name = "VoiceCallSpectrum" };
    private Button _callMute = null!, _callVision = null!, _callAdd = null!, _callEnd = null!;
    private VoiceVisionSource? _vision;
    private bool _visionReady;

    private void BuildVoiceCallBar()
    {
        Button Action(string name, string title, string path, int size, int duration = 220)
        {
            var button = MaterialControls.IconButton("VoiceCall" + name, Get(title), ChatIcon(path, size), 48);
            button.Width = button.Height = double.NaN;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.Transitions = new Transitions
            {
                new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(duration), Easing = MotionClock.Standard },
                new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(duration), Easing = MotionClock.Standard }
            };
            return button;
        }

        static Grid Side(Button first, Button last)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
            foreach (var button in new[] { first, last })
            {
                var circle = new Border
                {
                    CornerRadius = new CornerRadius(24), Child = button,
                    BoxShadow = BoxShadows.Parse("0 2 3 0 #33000000, 0 4 8 2 #22000000")
                };
                Grid.SetColumn(circle, button == first ? 0 : 2);
                row.Children.Add(circle);
            }
            return row;
        }

        _callAdd = Action("Attach", "Attach File", RoundedIcons.Add, 21);
        _callAdd.Click += ShowAttachmentMenu;
        _callVision = Action("Vision", "Live vision", WebChatIcons.Video, 21, 240);
        _callVision.Click += (_, _) => ShowVisionOptions();
        _callMute = Action("Mute", "Mute microphone", VoiceIcons.MicOff, 21);
        _callMute.Click += (_, _) =>
        {
            if (_voiceCall is not { } call) return;
            call.SetMuted(!call.Muted);
            UpdateCommands();
        };
        _callEnd = Action("End", "End voice chat", RoundedIcons.Clear, 22);
        _callEnd.Click += (_, _) =>
        {
            StopVoiceVision();
            _voiceCall?.Stop.Cancel();
        };
        VoiceMorph.Initialize(Side(_callAdd, _callVision), Side(_callMute, _callEnd), _spectrum);
        _voiceMeterClock.Tick += (_, _) =>
        {
            if (_voiceCall is { } call) PaintCallState(call);
        };
    }

    private void UpdateVoiceBar(VoiceCall? call)
    {
        if (call != null && _composerExpanded) SetComposerExpanded(false);
        VoiceMorph.SetCall(call != null, ReducedMotion, ComposerField, ComposerAttachmentScroll);
        if (call == null)
        {
            _voiceMeterClock.Stop();
            return;
        }
        if (!_voiceMeterClock.IsEnabled)
        {
            _voiceMeterClock.Start();
            _callEnd.Focus();
        }
        _callAdd.IsEnabled = AttachButton.IsEnabled;
        PaintCallState(call);
    }

    private void PaintCallState(VoiceCall call) => RenderCallControls(
        ResolveVoicePhase(call.Muted, call.Capturing, call.Processing, call.Playing, call.Waiting));

    // Pausing a reply for barge-in keeps Playing true. A new utterance can also
    // overlap recognition of the previous clip. Both yield the meter to the mic.
    internal static VoicePhase ResolveVoicePhase(bool muted, bool capturing, bool processing, bool playing, bool waiting) =>
        muted ? VoicePhase.Muted : capturing ? VoicePhase.Listening : processing ? VoicePhase.Transcribing :
        playing ? VoicePhase.Speaking : waiting ? VoicePhase.Thinking : VoicePhase.Listening;

    internal void RenderCallControls(VoicePhase phase)
    {
        bool muted = phase == VoicePhase.Muted;
        void Paint(Button button, string background, string foreground)
        {
            button.Background = (IBrush)Resources[background]!;
            button.Foreground = (IBrush)Resources[foreground]!;
        }
        Paint(_callMute, muted ? "Primary" : "Tonal2", muted ? "OnPrimary" : "Muted");
        Paint(_callAdd, "Tonal2", "Muted");
        Paint(_callVision, _visionReady ? "PrimaryContainer" : "Tonal2", _visionReady ? "OnPrimaryContainer" : "Muted");
        Paint(_callEnd, "ErrorContainer", "OnErrorContainer");
        AutomationProperties.SetName(_callMute, Get(muted ? "Unmute microphone" : "Mute microphone"));
        _spectrum.ShowPhase(phase, ReducedMotion);
    }

    private void UpdateVoiceSpectrum(ReadOnlySpan<byte> pcm, int sampleRate, bool playback)
    {
        if (_voiceCall is { Muted: false })
            _spectrum.Push(pcm, sampleRate, playback);
    }

    private void ShowVisionOptions()
    {
        var items = new List<WebMenuItem>
        {
            new("VoiceCamera", Get("Live camera"), WebChatIcons.Video, () => _ = StartVoiceVisionAsync(false)),
            new("VoiceScreen", Get("Share screen"), VoiceVisionSource.ShareScreenIcon, () => _ = StartVoiceVisionAsync(true))
        };
        if (_vision != null)
            items.Add(new("VoiceVisionStop", Get("Stop live vision"), VoiceIcons.Stop, StopVoiceVision, Destructive: true));
        OpenMessageMenu(_callVision, items, above: true);
    }

    private async Task StartVoiceVisionAsync(bool screen)
    {
        if (_voiceCall is not { } call || call.Stop.IsCancellationRequested) return;
        StopVoiceVision();
        var source = _vision = new VoiceVisionSource();
        source.Ended += () => Dispatcher.UIThread.Post(() =>
        {
            if (_vision == source) StopVoiceVision();
        });
        try
        {
            await source.StartAsync(this, screen, call.Stop.Token);
            if (_vision != source || _voiceCall != call || call.Stop.IsCancellationRequested) return;
            _visionReady = true;
            _callVision.Content = ChatIcon(screen ? VoiceVisionSource.ShareScreenIcon : WebChatIcons.Video, 21);
            AutomationProperties.SetName(_callVision, Get(screen ? "Sharing screen" : "Live camera"));
            PaintCallState(call);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (_vision == source) Notice(Get("Unable to start video. Please try again.")); }
        finally { if (_vision == source && !_visionReady) StopVoiceVision(); }
    }

    private async Task<byte[]?> CaptureVoiceFrameAsync(CancellationToken token)
    {
        if (_vision is not { } source || !_visionReady) return null;
        var jpeg = await source.SnapshotAsync(token);
        token.ThrowIfCancellationRequested();
        return _vision == source && _visionReady ? jpeg : null;
    }

    private void StopVoiceVision()
    {
        var source = _vision;
        if (source == null) return;
        _vision = null;
        _visionReady = false;
        source.Dispose();
        _callVision.Content = ChatIcon(WebChatIcons.Video, 21);
        AutomationProperties.SetName(_callVision, Get("Live vision"));
        if (_voiceCall is { } call) PaintCallState(call);
    }
}
