using Agora.Execution;
using Avalonia.Threading;
using NAudio.Wave;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class VoiceLifecycleTests
{
    // Use synthetic frames only. No audio device or speech provider is opened.
    private sealed class DelayedAudio : ICallAudio
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<byte[], int, bool> Frame = null!;
        public Func<int> Epoch = null!;
        public Action Started = null!;
        public CancellationToken Token;

        public Task CaptureAsync(string device, Func<byte[], int, bool> onFrame, CancellationToken token,
            Func<int> captureEpoch, Action? started)
        {
            Frame = onFrame;
            Epoch = captureEpoch;
            Started = started!;
            Token = token;
            if (device == "auto") return Release.Task;
            Switched.TrySetResult(device);
            started?.Invoke();
            return Task.Delay(Timeout.Infinite, token);
        }

        public string[] InstalledVoices() => throw new NotSupportedException();
        public Task<string> RecognizeAsync(VoiceProfile profile, byte[] wav, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<byte[]> SynthesizeAsync(VoiceProfile profile, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task PlayAsync(IWaveProvider reader, CancellationToken token, Func<bool>? hold, Action? playing, string device) =>
            throw new NotSupportedException();
    }

    internal static async Task CheckVoiceCaptureAsync(DesktopRuntime runtime)
    {
        var profile = new VoiceProfile("test", "test", "SYSTEM", Language: "en");
        var devices = new VoiceDeviceSession();
        var settings = new VoiceFillerAudio(runtime.Paths.Root, new SettingsWrites());
        var data = new byte[VoiceAudio.FrameBytes];
        foreach (var beforeStart in new[] { true, false })
        {
            var adapter = new DelayedAudio();
            using var lease = devices.TryBegin(VoiceDeviceSession.Mode.Call)!;
            int frames = 0, changes = 0;
            var call = new VoiceCall(profile, profile, runtime.ReadVoiceCall(), runtime, settings,
                (_, _, _) => frames++, lease.Token);
            call.Changed += () => changes++;
            var run = call.CaptureAsync(adapter, "auto");
            adapter.Started();
            if (!beforeStart)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Check(call.Connected && changes == 1, "device readiness is reported once");
                var epoch = adapter.Epoch();
                call.SetMuted(true);
                adapter.Frame(data, epoch);
                adapter.Frame(data, adapter.Epoch());
                call.SetMuted(false);
                adapter.Frame(data, epoch);
                Check(frames == 0, "late and muted microphone callbacks cannot feed a new turn");
                adapter.Frame(data, adapter.Epoch());
                Check(frames == 1, "unmuting accepts fresh microphone frames");
            }
            devices.Stop();
            adapter.Started();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Check(!run.IsCompleted && adapter.Token.IsCancellationRequested &&
                devices.TryBegin(VoiceDeviceSession.Mode.Dictation) == null, "device release is awaited after cancellation");
            Check(!adapter.Frame(data, adapter.Epoch()) && changes == (beforeStart ? 0 : 1),
                "stopped calls reject late device startup and audio");
            adapter.Release.SetResult();
            await run.WaitAsync(Limit);
            Check(!call.Connected && call.Stopped && frames == (beforeStart ? 0 : 1),
                "native release retires the call without reviving its meter");
        }
        using (var lease = devices.TryBegin(VoiceDeviceSession.Mode.Call)!)
        {
            var adapter = new DelayedAudio();
            int frames = 0;
            var call = new VoiceCall(profile, profile, runtime.ReadVoiceCall(), runtime, settings,
                (_, _, _) => frames++, lease.Token);
            var run = call.CaptureAsync(adapter, "auto");
            adapter.Started();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var old = adapter.Frame;
            call.SetMuted(true);
            call.SelectDevice(true, "speaker");
            Check(!adapter.Token.IsCancellationRequested, "Changing output keeps microphone capture alive");
            call.SelectDevice(false, "other");
            Check(adapter.Token.IsCancellationRequested && !adapter.Switched.Task.IsCompleted,
                "New microphone waits for native release");
            adapter.Release.SetResult();
            string target = await adapter.Switched.Task.WaitAsync(Limit);
            Check(target == "other" && call.Muted && !old(data, adapter.Epoch()), "Switch retains mute and rejects stale audio");
            call.SetMuted(false);
            adapter.Frame(data, adapter.Epoch());
            Check(frames == 1 && call.Connected, "New microphone delivers audio within the same call");
            call.End();
            await run.WaitAsync(Limit);
        }
        await devices.CloseAsync().WaitAsync(Limit);
    }
}
