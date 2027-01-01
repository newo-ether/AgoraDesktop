using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class VoiceCallBar : IDisposable
{
    private readonly Window host;
    private readonly Func<bool> reducedMotion;
    private readonly DispatcherTimer meter = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly VoiceMorphHost morph;
    private readonly Grid field;
    private readonly ScrollViewer attachments;
    private VoiceCall? current;
    public event EventHandler<RoutedEventArgs>? Attach;
    public event Action<Button, List<MaterialMenuItem>>? Menu;
    public event Action<string>? Notice;
    public CallAudio.Spectrum Spectrum => _spectrum.Push;
    private static MaterialIcon Icon(string path, int size) => new() { Data = StreamGeometry.Parse(path), Width = size, Height = size, Viewport = 24 };

    private readonly VoiceSpectrum _spectrum = new() { Name = "VoiceCallSpectrum" };
    private Button _callMute = null!, _callVision = null!, _callAdd = null!, _callEnd = null!;

    public VoiceCallBar(Window host, Func<bool> reducedMotion)
    {
        this.host = host;
        this.reducedMotion = reducedMotion;
        morph = host.FindControl<VoiceMorphHost>("VoiceMorph")!;
        field = host.FindControl<Grid>("ComposerField")!;
        attachments = host.FindControl<ScrollViewer>("ComposerAttachmentScroll")!;
        Button Action(string name, string title, string path, int size, int duration = 220)
        {
            var button = MaterialControls.IconButton("VoiceCall" + name, Get(title), Icon(path, size), 48);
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
        _callAdd.Click += (sender, args) => { if (current is { Stopped: false }) Attach?.Invoke(sender, args); };
        _callVision = Action("Vision", "Live Vision", ChatIcons.Video, 21, 240);
        _callVision.Click += (_, _) => ShowVisionOptions();
        _callMute = Action("Mute", "Mute microphone", VoiceIcons.MicOff, 21);
        _callMute.Click += (_, _) =>
        {
            if (current is not { Stopped: false } call) return;
            call.SetMuted(!call.Muted);
            PaintCallState(call);
        };
        _callEnd = Action("End", "End voice chat", RoundedIcons.Clear, 22);
        _callEnd.Click += (_, _) =>
        {
            current?.End();
        };
        morph.Initialize(Side(_callAdd, _callVision), Side(_callMute, _callEnd), _spectrum);
        meter.Tick += (_, _) =>
        {
            if (current is { } call) PaintCallState(call);
        };
    }

    private Action<bool>? switchSlot;

    internal void BindDevices(VoiceDevices? devices, Action<Button, List<MaterialMenuItem>> show)
    {
        if (devices == null) return;
        var button = host.FindControl<Button>("CallAudioButton")!;
        var create = host.FindControl<Button>("NewChatButton")!;
        int revision = 0;
        async Task RefreshIcon()
        {
            int ticket = ++revision;
            var geometry = await devices.OutputIconAsync();
            if (ticket == revision && current != null) button.Content = Icon(geometry, 24);
        }
        button.Click += async (_, _) =>
        {
            if (current is not { Stopped: false } owner) return;
            _ = RefreshIcon();
            await devices.OpenAsync(null, () => current == owner && !owner.Stopped && button.IsEffectivelyVisible,
                items => show(button, items), (output, id) =>
                {
                    owner.SelectDevice(output, id);
                    if (output) _ = RefreshIcon();
                }, text => Notice?.Invoke(text));
        };
        switchSlot = active =>
        {
            if (active)
            {
                button.Content = Icon(VoiceIcons.VolumeUp, 24);
                AutomationProperties.SetName(button, Get("Audio Devices"));
                ToolTip.SetTip(button, Get("Audio Devices"));
                _ = RefreshIcon();
            }
            Fade(button, active);
            Fade(create, !active);
        };

        async void Fade(Button item, bool showing)
        {
            bool animate = !reducedMotion();
            item.Transitions = animate ? new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) }
            } : null;
            if (showing) item.IsVisible = true;
            item.IsHitTestVisible = item.Focusable = showing;
            item.Opacity = showing ? 1 : 0;
            if (!showing)
            {
                if (animate) await Task.Delay(180);
                if (!item.IsHitTestVisible) item.IsVisible = false;
            }
        }
    }

    public void Present(VoiceCall? call, bool canAttach)
    {
        if (call != current)
        {
            current = call;
            switchSlot?.Invoke(call != null);
            ResetVisionButton();
        }
        morph.SetCall(call != null, reducedMotion(), field, attachments);
        if (call == null)
        {
            meter.Stop();
            return;
        }
        if (!meter.IsEnabled)
        {
            meter.Start();
            _callEnd.Focus();
        }
        _callAdd.IsEnabled = canAttach;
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
            button.Background = (IBrush)host.Resources[background]!;
            button.Foreground = (IBrush)host.Resources[foreground]!;
        }
        Paint(_callMute, muted ? "Primary" : "Tonal2", muted ? "OnPrimary" : "Muted");
        Paint(_callAdd, "Tonal2", "Muted");
        bool ready = current?.Vision.Ready == true;
        Paint(_callVision, ready ? "PrimaryContainer" : "Tonal2", ready ? "OnPrimaryContainer" : "Muted");
        Paint(_callEnd, "ErrorContainer", "OnErrorContainer");
        AutomationProperties.SetName(_callMute, Get(muted ? "Unmute microphone" : "Mute microphone"));
        _spectrum.ShowPhase(phase, reducedMotion());
    }

    private void ShowVisionOptions()
    {
        if (current is not { Stopped: false } call) return;
        var items = new List<MaterialMenuItem>
        {
            new("VoiceCamera", Get("Live Camera"), ChatIcons.Video, () => _ = StartVisionAsync(call, false)),
            new("VoiceScreen", Get("Share Screen"), IVoiceVision.ShareScreenIcon, () => _ = StartVisionAsync(call, true))
        };
        if (call.Vision.Active)
            items.Add(new("VoiceVisionStop", Get("Stop Live Vision"), VoiceIcons.Stop, () => StopVision(call), Destructive: true));
        Menu?.Invoke(_callVision, items);
    }

    private async Task StartVisionAsync(VoiceCall call, bool screen)
    {
        if (current != call || call.Stopped) return;
        StopVision(call);
        try
        {
            if (!await call.Vision.StartAsync(DesktopPlatform.Current.CreateVision(), host, screen,
                call.Token, () => StopVision(call)) || current != call || call.Stopped) return;
            _callVision.Content = Icon(screen ? IVoiceVision.ShareScreenIcon : ChatIcons.Video, 21);
            AutomationProperties.SetName(_callVision, Get(screen ? "Sharing screen" : "Live camera"));
            PaintCallState(call);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (current == call && !call.Stopped) Notice?.Invoke(Get("Unable to start video. Please try again.")); }
    }

    private void StopVision(VoiceCall call)
    {
        if (current != call || !call.Vision.Stop()) return;
        ResetVisionButton();
        PaintCallState(call);
    }

    private void ResetVisionButton()
    {
        _callVision.Content = Icon(ChatIcons.Video, 21);
        AutomationProperties.SetName(_callVision, Get("Live Vision"));
    }

    public void Dispose()
    {
        meter.Stop();
        current?.End();
        current = null;
    }
}
