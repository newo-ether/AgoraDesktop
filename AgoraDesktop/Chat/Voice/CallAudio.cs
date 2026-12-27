using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using NAudio.Wave;

namespace AgoraDesktop;

internal interface ICallAudio
{
    string[] InstalledVoices();
    Task CaptureAsync(string device, Func<byte[], int, bool> onFrame, CancellationToken token,
        Func<int> captureEpoch, Action? started);
    Task<string> RecognizeAsync(VoiceProfile profile, byte[] wav, CancellationToken token);
    Task<byte[]> SynthesizeAsync(VoiceProfile profile, string text, CancellationToken token);
    Task PlayAsync(IWaveProvider reader, CancellationToken token, Func<bool>? hold, Action? playing);
}

internal static class CallAudio
{
    private static ICallAudio Local => DesktopPlatform.Current.Audio;
    public static string[] InstalledVoices() => Local.InstalledVoices();

    // Silent until an explicit recording action. Input and output samples are never written to a temp file.
    public static Task CaptureAsync(string device, Func<byte[], bool> onFrame, CancellationToken token, Action? started = null) =>
        CaptureAsync(device, (frame, _) => onFrame(frame), token, () => 0, started);

    public static Task CaptureAsync(string device, Func<byte[], int, bool> onFrame, CancellationToken token,
        Func<int> captureEpoch, Action? started = null) =>
        Local.CaptureAsync(device, onFrame, token, captureEpoch, started);

    public static Task<string> RecognizeAsync(DesktopRuntime runtime, VoiceProfile profile, byte[] wav, CancellationToken token, string? key = null)
    {
        if (profile.Cloud) return runtime.TranscribeSpeechAsync(profile, wav, token, key);
        return Local.RecognizeAsync(profile, wav, token);
    }

    public static async Task<byte[]> SynthesizeAsync(DesktopRuntime runtime, VoiceProfile profile, string text,
        CancellationToken token, string? key = null)
    {
        if (!profile.Cloud) return await Local.SynthesizeAsync(profile, text, token).ConfigureAwait(false);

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

    private static Task PlayProviderAsync(IWaveProvider reader, CancellationToken token,
        Func<bool>? hold, Spectrum? spectrum, Action? playing) =>
        Local.PlayAsync(spectrum == null ? reader : new MeteredProvider(reader, spectrum), token, hold, playing);
}
