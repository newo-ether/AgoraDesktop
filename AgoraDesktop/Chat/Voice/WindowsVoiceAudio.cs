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
    public static async Task CaptureAsync(string device, Func<byte[], bool> onFrame, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        using var mic = new WaveInEvent { DeviceNumber = Device(device), BufferMilliseconds = VoiceAudio.FrameMilliseconds,
            NumberOfBuffers = 4, WaveFormat = new WaveFormat(VoiceAudio.Rate, 16, 1) };
        var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
        mic.DataAvailable += (_, e) =>
        {
            if (!frames.Writer.TryWrite(e.Buffer.AsSpan(0, e.BytesRecorded).ToArray()))
                frames.Writer.TryComplete(new IOException("Audio input interrupted."));
        };
        mic.RecordingStopped += (_, e) => frames.Writer.TryComplete(e.Exception);
        mic.StartRecording();
        try
        {
            var frame = new byte[VoiceAudio.FrameBytes];
            int filled = 0;
            await foreach (var chunk in frames.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                for (int i = 0; i < chunk.Length;)
                {
                    int count = Math.Min(frame.Length - filled, chunk.Length - i);
                    Buffer.BlockCopy(chunk, i, frame, filled, count);
                    filled += count; i += count;
                    if (filled != frame.Length) continue;
                    token.ThrowIfCancellationRequested();
                    if (!onFrame(frame)) return;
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

    public static async Task PlayAsync(byte[] wave, CancellationToken token, Func<bool>? hold = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        using var source = new MemoryStream(wave, false);
        using var reader = new WaveFileReader(source);
        using var player = new WaveOutEvent { DesiredLatency = 90 };
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is { } error) done.TrySetException(error);
            else done.TrySetResult();
        };
        player.Init(reader);
        player.Play();
        try
        {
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
