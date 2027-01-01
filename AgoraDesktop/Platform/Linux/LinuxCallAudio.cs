using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using NAudio.Wave;

namespace AgoraDesktop;

internal sealed class LinuxCallAudio : ICallAudio
{
    private readonly Lazy<string[]> _voices = new(ReadVoices);
    public string[] InstalledVoices() => _voices.Value;

    private static string[] ReadVoices()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            byte[] data = LinuxAudioProcess.RunAsync("espeak-ng", ["--voices"], default, timeout.Token)
                .GetAwaiter().GetResult();
            return Encoding.UTF8.GetString(data).Split('\n').Skip(1)
                .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(row => row.Length >= 5).Select(row => row[1]).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { return []; }
    }

    private static async Task<string?> FindDeviceAsync(string device, CancellationToken token)
    {
        if (device is not ("headset" or "builtin" or "built-in" or "microphone")) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            byte[] data = await LinuxAudioProcess.RunAsync("pactl", ["--format=json", "list", "sources"],
                default, cts.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(data);
            foreach (var node in json.RootElement.EnumerateArray())
            {
                if (!node.TryGetProperty("name", out var value) || value.GetString() is not { } name ||
                    name.EndsWith(".monitor", StringComparison.Ordinal)) continue;
                string properties = node.GetRawText().ToLowerInvariant();
                bool headset = properties.Contains("headset") || properties.Contains("headphone") || name.Contains("bluez_input");
                if (device == "headset" ? headset : !headset && name.StartsWith("alsa_input.pci-", StringComparison.Ordinal))
                    return name;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or OperationCanceledException)
        { token.ThrowIfCancellationRequested(); }
        return null;
    }

    public async Task CaptureAsync(string device, Func<byte[], int, bool> onFrame, CancellationToken token,
        Func<int> captureEpoch, Action? started)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var args = new List<string> { "--raw", "--client-name=Agora Desktop", "--channels=1",
            "--format=s16le", "--rate=" + VoiceAudio.Rate, "--latency-msec=40" };
        if (await FindDeviceAsync(device, token).ConfigureAwait(false) is { } name) args.Add("--device=" + name);
        using var mic = new LinuxAudioProcess("parec", args.ToArray(), token);
        var frame = new byte[VoiceAudio.FrameBytes];
        bool ready = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int epoch = captureEpoch();
            try { await mic.Reader.ReadExactlyAsync(frame, token).ConfigureAwait(false); }
            catch (IOException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            token.ThrowIfCancellationRequested();
            if (!ready) { ready = true; started?.Invoke(); }
            if (epoch == captureEpoch() && !onFrame(frame, epoch)) return;
        }
    }

    public async Task<string> RecognizeAsync(VoiceProfile profile, byte[] wav, CancellationToken token)
    {
        if (profile.PrimaryLanguage is not ("" or "en"))
            throw new InvalidOperationException("Select an English offline model or configure a speech provider for this language.");
        using var source = new MemoryStream(wav, false);
        using var reader = new WaveFileReader(source);
        if (reader.WaveFormat is not { SampleRate: 16000, BitsPerSample: 16, Channels: 1, Encoding: WaveFormatEncoding.Pcm })
            throw new InvalidDataException("Unsupported speech input.");
        if (File.Exists("/usr/bin/pocketsphinx_continuous"))
        {
            var raw = new byte[checked((int)reader.Length)];
            reader.ReadExactly(raw);
            var text = await LinuxAudioProcess.RunAsync("pocketsphinx_continuous",
                ["-infile", "/dev/stdin", "-logfn", "/dev/null"], raw, token).ConfigureAwait(false);
            return Encoding.UTF8.GetString(text).Trim();
        }

        byte[] data = await LinuxAudioProcess.RunAsync("pocketsphinx", ["single"], wav, token).ConfigureAwait(false);
        var results = new List<string>();
        foreach (var line in Encoding.UTF8.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var parsed = JsonDocument.Parse(line);
            if (parsed.RootElement.TryGetProperty("t", out var t) && t.GetString() is { } value) results.Add(value);
        }
        return string.Join(" ", results);
    }

    public async Task<byte[]> SynthesizeAsync(VoiceProfile profile, string text, CancellationToken token)
    {
        string language = profile.PrimaryLanguage switch { "zh" => "cmn", "" => "en", var s => s };
        if (profile.Voice != "" && InstalledVoices().Contains(profile.Voice, StringComparer.Ordinal)) language = profile.Voice;
        if (!InstalledVoices().Contains(language, StringComparer.Ordinal)) language = "en-us";
        var rate = Math.Clamp((int)Math.Round(175 * profile.Speed), 80, 450).ToString(CultureInfo.InvariantCulture);
        byte[] result = await LinuxAudioProcess.RunAsync("espeak-ng", ["--stdin", "--stdout", "-v", language, "-s", rate],
            Encoding.UTF8.GetBytes(text), token, 48_000_000).ConfigureAwait(false);
        // eSpeak streams a WAV with open-ended sizes to stdout. Give the shared decoder a finite stream.
        if (result.Length <= 44 || !result.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !result.AsSpan(36, 4).SequenceEqual("data"u8))
            throw new InvalidDataException("No speech audio received.");
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(40), result.Length - 44);
        return result;
    }

    public async Task PlayAsync(IWaveProvider reader, CancellationToken token, Func<bool>? hold, Action? playing, string device)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        token.ThrowIfCancellationRequested();
        using var output = new LinuxPcmOutput(reader.WaveFormat);
        var buffer = new byte[reader.WaveFormat.ConvertLatencyToByteSize(20)];
        bool Running() => hold?.Invoke() != true;
        while (!Running()) await Task.Delay(20, token).ConfigureAwait(false);
        playing?.Invoke();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = reader.Read(buffer, 0, buffer.Length);
            if (count <= 0) break;
            await output.WriteAsync(buffer, count, Running, static () => false, token).ConfigureAwait(false);
        }
        await output.DrainAsync(token).ConfigureAwait(false);
    }
}
