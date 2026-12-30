using System.Buffers.Binary;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class VoiceSpectrumTests
{
    internal static async Task CheckVoiceSpectrumAsync()
    {
        static byte[] Tone(int hz, int rate = 16000)
        {
            var buffer = new byte[1024];
            for (int i = 0; i < buffer.Length / 2; i++)
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 2),
                    (short)(18000 * Math.Sin(Math.Tau * hz * i / rate)));
            return buffer;
        }
        var low = Tone(600);
        var high = Tone(3000, 24000);
        var levels = new double[7];
        VoiceSpectrum.Analyze(new byte[512], 16000, levels);
        Check(levels.All(x => x == 0), "Silence starts at the seven minimum-height dots");
        VoiceSpectrum.Analyze(low, 16000, levels);
        Check(levels[1] > .3 && levels[1] == levels.Max() && levels.All(x => x is >= 0 and <= .58),
            "16 kHz microphone tone excites the expected speech band with Compose attack");
        for (int i = 0; i < 30; i++) VoiceSpectrum.Analyze([], 16000, levels);
        Check(levels.All(x => x == 0), "Idle spectrum decays to zero");
        VoiceSpectrum.Analyze([.. low, .. high, 255], 24000, levels);
        Check(levels[6] > .3 && levels[6] == levels.Max() && levels[1] < .01,
            "24 kHz playback uses the most recent complete PCM samples and their own sample rate");

        var view = new VoiceSpectrum();
        var host = new Window { Width = 220, Height = 100, Content = view, ShowInTaskbar = false };
        host.Resources["Primary"] = Brushes.Teal;
        host.Resources["Secondary"] = Brushes.Purple;
        host.Resources["Tertiary"] = Brushes.Blue;
        host.Resources["Muted"] = Brushes.Gray;
        host.Show();
        try
        {
            view.ShowPhase(VoicePhase.Transcribing, true);
            Check(view.Width == 72 && view.Height == 26 && view.Levels[3] > view.Levels[2] &&
                view.BarColor == Colors.Purple && !view.IsClockRunning,
                "Reduced-motion transcription holds the centered secondary-color sweep");
            view.ShowPhase(VoicePhase.Thinking, false);
            var before = view.Levels.ToArray();
            await Task.Delay(120);
            Check(view.IsClockRunning && !view.Levels.SequenceEqual(before), "Thinking moves the seven bars");
            view.IsVisible = false;
            Check(!view.IsClockRunning, "Hidden spectrum releases the frame clock");
            view.IsVisible = true;
            Check(view.IsClockRunning, "Visible thinking spectrum restarts");
            view.ShowPhase(VoicePhase.Speaking, true);
            await Task.Run(() => view.Push(high, 24000, playback: true));
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Check(view.BarColor == Colors.Blue && view.Levels[6] > .3,
                "Playback updates tertiary-colored bars from a worker thread");
            VoicePhase Overlap(bool capturing, bool processing = false, bool muted = false) =>
                VoiceCallBar.ResolveVoicePhase(muted, capturing, processing, playing: true, waiting: true);
            view.ShowPhase(Overlap(capturing: true), true);
            await Task.Run(() =>
            {
                view.Push(low, 16000, playback: false);
                view.Push(high, 24000, playback: true); // late callback from paused speech
            });
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Check(view.BarColor == Colors.Teal && view.Levels[1] > .3 && view.Levels[6] < .01 &&
                AutomationProperties.GetName(view) == UiText.Get("Listening"),
                "Barge-in shows primary microphone bars and discards late playback");
            Check(Overlap(true, processing: true) == VoicePhase.Listening &&
                VoiceCallBar.ResolveVoicePhase(false, true, false, false, true) == VoicePhase.Listening &&
                Overlap(false, processing: true) == VoicePhase.Transcribing &&
                Overlap(false) == VoicePhase.Speaking,
                "Continued speech overrides transcription and thinking until playback resumes");
            view.ShowPhase(Overlap(true, processing: true, muted: true), true);
            Check(view.BarColor.A == 107 && view.Levels.ToArray().All(x => x == 0) && !view.IsClockRunning &&
                AutomationProperties.GetName(view) == UiText.Get("Microphone muted"),
                "Muted state uses low-contrast dots and accessible status");
            view.ShowPhase(VoicePhase.Listening, true);
            Check(view.BarColor == Colors.Teal, "Listening reuses the current primary color");
            view.ShowPhase(VoicePhase.Listening, false);
            for (int pass = 0; pass < 10; pass++)
            {
                view.Push(low, 16000, playback: false);
                await Task.Delay(10);
            }
            Check(view.Levels[1] > .1, "Rapid capture updates do not starve the interpolation");
            long deadline = Environment.TickCount64 + 2000;
            while (view.IsClockRunning && Environment.TickCount64 < deadline) await Task.Delay(20);
            Check(!view.IsClockRunning && view.Levels.ToArray().All(x => x == 0),
                "Pausing the stream releases the frame clock after the last bar settles");
            view.ShowPhase(VoicePhase.Thinking, false);
            host.Content = null;
            Check(!view.IsClockRunning, "Detached spectrum no longer subscribes to frames");
        }
        finally { host.Close(); }
    }
}
