using System;
using System.Collections.Generic;
using System.IO;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Agora.Execution;
using NAudio.Wave;

namespace AgoraDesktop;

internal static class WindowsVoiceAudio
{
    public static string[] InstalledVoices()
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            using var engine = new SpeechSynthesizer();
            var names = new List<string>();
            foreach (var voice in engine.GetInstalledVoices())
                if (voice.Enabled) names.Add(voice.VoiceInfo.Name);
            return names.ToArray();
        }
        catch { return []; }
    }

    // Silent until an explicit recording action. Input and output samples are never written to a temp file.
    public static Task CaptureAsync(string device, Func<byte[], bool> onFrame, CancellationToken token, Action? started = null) =>
        CaptureAsync(device, (frame, _) => onFrame(frame), token, () => 0, started);

    public static async Task CaptureAsync(string device, Func<byte[], int, bool> onFrame, CancellationToken token,
        Func<int> captureEpoch, Action? started = null)
    {
        // WinMM enumeration, opening and teardown can block on the driver.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        using var mic = new WaveInEvent { DeviceNumber = Device(device), BufferMilliseconds = VoiceAudio.FrameMilliseconds,
            NumberOfBuffers = 4, WaveFormat = new WaveFormat(VoiceAudio.Rate, 16, 1) };
        var frames = Channel.CreateBounded<(byte[] Data, int Epoch)>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
        mic.DataAvailable += (_, e) =>
        {
            int epoch = captureEpoch();
            if (!frames.Writer.TryWrite((e.Buffer.AsSpan(0, e.BytesRecorded).ToArray(), epoch)))
                frames.Writer.TryComplete(new IOException("Audio input interrupted."));
        };
        mic.RecordingStopped += (_, e) => frames.Writer.TryComplete(e.Exception);
        token.ThrowIfCancellationRequested();
        mic.StartRecording();
        try
        {
            token.ThrowIfCancellationRequested();
            started?.Invoke();
            var frame = new byte[VoiceAudio.FrameBytes];
            int filled = 0;
            int frameEpoch = captureEpoch();
            await foreach (var (chunk, epoch) in frames.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (epoch != captureEpoch()) continue;
                if (epoch != frameEpoch) { filled = 0; frameEpoch = epoch; }
                for (int i = 0; i < chunk.Length;)
                {
                    int count = Math.Min(frame.Length - filled, chunk.Length - i);
                    Buffer.BlockCopy(chunk, i, frame, filled, count);
                    filled += count; i += count;
                    if (filled != frame.Length) continue;
                    token.ThrowIfCancellationRequested();
                    if (!onFrame(frame, epoch)) return;
                    filled = 0;
                }
            }
        }
        finally { mic.StopRecording(); }
    }

    private static int Device(string device)
    {
        if (device == "auto") return -1;
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            string label = WaveInEvent.GetCapabilities(i).ProductName.ToLowerInvariant();
            bool headset = label.Contains("headset") || label.Contains("headphone") || label.Contains("hands-free") || label.Contains("耳机");
            if (device == "headset" ? headset : !headset && (label.Contains("array") || label.Contains("built-in") || label.Contains("阵列")))
                return i;
        }
        return -1;
    }

    public static Task<string> RecognizeAsync(DesktopRuntime runtime, VoiceProfile profile, byte[] wav, CancellationToken token, string? key = null)
    {
        if (profile.Cloud) return runtime.TranscribeSpeechAsync(profile, wav, token, key);
        return Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            RecognizerInfo? info = null;
            foreach (var locale in SpeechRecognitionEngine.InstalledRecognizers())
                if (locale.Culture.TwoLetterISOLanguageName == profile.PrimaryLanguage) { info = locale; break; }
            using var recognizer = info is null ? new SpeechRecognitionEngine() : new SpeechRecognitionEngine(info);
            using var stream = new MemoryStream(wav, false);
            recognizer.SetInputToWaveStream(stream);
            recognizer.LoadGrammar(new DictationGrammar());
            using var registration = token.Register(() =>
            {
                if (OperatingSystem.IsWindows())
                    try { recognizer.RecognizeAsyncCancel(); } catch (InvalidOperationException) { }
            });
            var text = new System.Text.StringBuilder();
            while (!token.IsCancellationRequested && recognizer.Recognize() is { } result)
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(result.Text);
            }
            token.ThrowIfCancellationRequested();
            return text.ToString();
        }, token);
    }

    public static async Task<byte[]> SynthesizeAsync(DesktopRuntime runtime, VoiceProfile profile, string text,
        CancellationToken token, string? key = null)
    {
        if (!profile.Cloud) return await Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var engine = new SpeechSynthesizer();
            using var output = new MemoryStream();
            if (profile.Voice != "") engine.SelectVoice(profile.Voice);
            else if (profile.PrimaryLanguage != "")
            {
                foreach (var voice in engine.GetInstalledVoices())
                    if (voice.Enabled && voice.VoiceInfo.Culture.TwoLetterISOLanguageName == profile.PrimaryLanguage)
                    {
                        engine.SelectVoice(voice.VoiceInfo.Name);
                        break;
                    }
            }
            engine.Rate = (int)Math.Clamp(Math.Round(Math.Log2(profile.Speed) * 5), -10, 10);
            engine.SetOutputToWaveStream(output);
            using var registration = token.Register(engine.SpeakAsyncCancelAll);
            engine.Speak(text);
            engine.SetOutputToNull();
            token.ThrowIfCancellationRequested();
            return output.ToArray();
        }, token).ConfigureAwait(false);

        using var bytes = new MemoryStream();
        await foreach (var chunk in runtime.SynthesizeSpeechAsync(profile, text, token, key).ConfigureAwait(false))
        {
            if (bytes.Length + chunk.Length > 48_000_000) throw new InvalidDataException("Speech audio is too large.");
            bytes.Write(chunk);
        }
        if (bytes.Length < 2) throw new InvalidDataException("No speech audio received.");
        return bytes.GetBuffer().AsSpan(0, (int)bytes.Length).StartsWith("RIFF"u8) ? bytes.ToArray()
            : VoiceAudio.Wave(bytes.GetBuffer().AsSpan(0, (int)bytes.Length), 24000);
    }

    internal delegate void Spectrum(ReadOnlySpan<byte> pcm, int rate, bool playback);

    private sealed class MeteredProvider(IWaveProvider source, Spectrum update) : IWaveProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(byte[] buffer, int offset, int count)
        {
            int length = source.Read(buffer, offset, count);
            if (length > 0 && WaveFormat is { BitsPerSample: 16, Channels: 1, Encoding: WaveFormatEncoding.Pcm })
                update(buffer.AsSpan(offset, length), WaveFormat.SampleRate, true);
            return length;
        }
    }

    public static async Task PlayAsync(byte[] wave, CancellationToken token, Func<bool>? hold = null, Spectrum? spectrum = null, Action? playing = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        using var source = new MemoryStream(wave, false);
        using var reader = new WaveFileReader(source);
        await PlayProviderAsync(reader, token, hold, spectrum, playing).ConfigureAwait(false);
    }

    // Fetch at most one sentence ahead. A raw PCM response feeds a bounded playout buffer
    // while later packets are still in flight; a WAV retains its declared sample rate.
    public static async Task SpeakAsync(DesktopRuntime runtime, VoiceProfile profile, string text,
        Task previous, Action playing, Func<bool>? hold, Spectrum? spectrum, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        token.ThrowIfCancellationRequested();
        if (!profile.Cloud)
        {
            var wave = await SynthesizeAsync(runtime, profile, text, token).ConfigureAwait(false);
            await previous.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await PlayAsync(wave, token, hold, spectrum, playing).ConfigureAwait(false);
            return;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        BufferedWaveProvider? pcm = null;
        Task? playback = null;
        var stream = runtime.SynthesizeSpeechAsync(profile, text, stop.Token);
        try
        {
            await foreach (var packet in VoiceSpeechStream.ReadAsync(stream, stop.Token).ConfigureAwait(false))
            {
                if (pcm == null)
                {
                    await previous.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (packet.IsWave)
                    {
                        await PlayAsync(packet.Data, token, hold, spectrum, playing).ConfigureAwait(false);
                        return;
                    }
                    pcm = new BufferedWaveProvider(new WaveFormat(24000, 16, 1))
                    {
                        BufferDuration = TimeSpan.FromSeconds(1),
                        ReadFully = true
                    };
                }
                int offset = 0;
                while (offset < packet.Data.Length)
                {
                    token.ThrowIfCancellationRequested();
                    if (playback?.IsCompleted == true)
                    {
                        await playback.ConfigureAwait(false);
                        throw new IOException("Audio output stopped.");
                    }
                    int count = Math.Min(pcm.BufferLength - pcm.BufferedBytes, packet.Data.Length - offset) & ~1;
                    if (count == 0) { await Task.Delay(15, token).ConfigureAwait(false); continue; }
                    pcm.AddSamples(packet.Data, offset, count);
                    offset += count;
                    playback ??= PlayProviderAsync(pcm, stop.Token, hold, spectrum, playing);
                }
            }
            if (pcm != null) pcm.ReadFully = false;
            if (playback != null) await playback.ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            if (playback != null) await playback.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task PlayProviderAsync(IWaveProvider reader, CancellationToken token,
        Func<bool>? hold, Spectrum? spectrum, Action? playing)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var player = new WaveOutEvent { DesiredLatency = 90 };
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is { } error) done.TrySetException(error);
            else done.TrySetResult();
        };
        player.Init(spectrum == null ? reader : new MeteredProvider(reader, spectrum));
        while (hold?.Invoke() == true) await Task.Delay(30, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        player.Play();
        try
        {
            playing?.Invoke();
            while (hold is not null && !done.Task.IsCompleted)
            {
                if (hold()) { if (player.PlaybackState == PlaybackState.Playing) player.Pause(); }
                else if (player.PlaybackState == PlaybackState.Paused) player.Play();
                await Task.Delay(30, token).ConfigureAwait(false);
            }
            await done.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally { player.Stop(); }
    }
}
