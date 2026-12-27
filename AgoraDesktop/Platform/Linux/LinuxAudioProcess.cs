using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace AgoraDesktop;

// Keep the PCM stream on private pipes. These tools use both PulseAudio and
// the Pulse compatibility server provided by PipeWire.
internal sealed class LinuxAudioProcess : IDisposable
{
    private readonly Process _process;
    private readonly Task _errors;
    private readonly CancellationTokenRegistration _kill;
    internal LinuxAudioProcess(string tool, string[] arguments, CancellationToken token = default,
        bool input = false, bool output = true)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("/usr/bin/" + tool)
        {
            UseShellExecute = false, RedirectStandardInput = input, RedirectStandardOutput = output,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        try { _process = Process.Start(info) ?? throw new IOException("Unable to start " + tool); }
        catch (System.ComponentModel.Win32Exception e) { throw new IOException("Install " + tool + " for local audio.", e); }
        _errors = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _kill = token.Register(Stop);
    }
    internal Stream Reader => _process.StandardOutput.BaseStream;
    internal Stream Writer => _process.StandardInput.BaseStream;
    internal async Task WaitAsync(CancellationToken token)
    {
        await _process.WaitForExitAsync(token).ConfigureAwait(false);
        await _errors.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_process.ExitCode != 0) throw new IOException("Local audio service unavailable.");
    }
    internal static async Task<byte[]> RunAsync(string tool, string[] args, ReadOnlyMemory<byte> input,
        CancellationToken token, int limit = 1_000_000)
    {
        using var process = new LinuxAudioProcess(tool, args, token, input: true);
        async Task Feed()
        {
            try { await process.Writer.WriteAsync(input, token).ConfigureAwait(false); }
            finally { process.Writer.Close(); }
        }
        var feed = Feed();
        try
        {
            using var result = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (await process.Reader.ReadAsync(buffer, token).ConfigureAwait(false) is var read && read > 0)
            {
                if (result.Length + read > limit) throw new InvalidDataException("Excessive audio output.");
                result.Write(buffer, 0, read);
            }
            await feed.ConfigureAwait(false);
            await process.WaitAsync(token).ConfigureAwait(false);
            return result.ToArray();
        }
        finally
        {
            process.Stop();
            await feed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
    private void Stop()
    {
        try { if (!_process.HasExited) _process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    public void Dispose()
    {
        _kill.Dispose();
        Stop();
        _process.Dispose();
    }
}

internal sealed class LinuxPcmOutput : IPcmOutput
{
    private readonly LinuxAudioProcess _sink;

    internal LinuxPcmOutput(WaveFormat? format = null)
    {
        format ??= new WaveFormat(48000, 16, 2);
        string type = (format.Encoding, format.BitsPerSample) switch
        {
            (WaveFormatEncoding.Pcm, 8) => "u8",
            (WaveFormatEncoding.Pcm, 16) => "s16le",
            (WaveFormatEncoding.Pcm, 24) => "s24le",
            (WaveFormatEncoding.Pcm, 32) => "s32le",
            (WaveFormatEncoding.IeeeFloat, 32) => "float32le",
            _ => throw new InvalidDataException("Unsupported speech format.")
        };
        _sink = new LinuxAudioProcess("pacat", ["--playback", "--raw", "--client-name=Agora Desktop",
            "--latency-msec=40", "--process-time-msec=10", "--format=" + type, "--rate=" + format.SampleRate,
            "--channels=" + format.Channels], input: true, output: false);
    }

    public async Task WriteAsync(byte[] bytes, int count, Func<bool> playing, Func<bool> muted, CancellationToken token)
    {
        while (!playing()) await Task.Delay(10, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (muted()) Array.Clear(bytes, 0, count);
        await _sink.Writer.WriteAsync(bytes.AsMemory(0, count), token).ConfigureAwait(false);
    }

    public async Task DrainAsync(CancellationToken token)
    {
        _sink.Writer.Close();
        await _sink.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
    }
    public void Dispose() => _sink.Dispose();
}
