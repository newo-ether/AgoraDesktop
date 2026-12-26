using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgoraDesktop;

// FFmpeg owns demuxing/decoding; this owner bounds buffering and coordinates playback lifetime.
internal sealed class WindowsMediaPlayer : IAsyncDisposable
{
    private readonly string _path;
    private readonly Stream _source;
    private readonly Func<byte[], long, Task> _frame;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _decode;
    private Task _run = Task.CompletedTask, _opening = Task.CompletedTask;
    private bool _playing, _disposed, _muted;
    public bool HasAudio { get; private set; }
    public bool AudioOutputUnavailable { get; private set; }
    public long AudioBytesWritten { get; private set; }
    public bool IsMuted { get { lock (_gate) return _muted; } }
    public void Mute(bool muted) { lock (_gate) _muted = muted; }
    private long _seek, _version, _position;
    public const int Width = 640, Height = 360;
    public event Action<int, int>? Changed;
    public bool IsDisposed { get { lock (_gate) return _disposed; } }
    public long Position => Interlocked.Read(ref _position);
    public long Duration { get; private set; }
    public bool IsPlaying { get { lock (_gate) return _playing; } }

    public WindowsMediaPlayer(string path, string root, Func<byte[], long, Task> frame)
    {
        _source = MessageAttachments.OpenOwned(path, root, video: true);
        _path = path; _frame = frame;
    }
    public Task OpenAsync()
    {
        lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(WindowsMediaPlayer)); return _opening = OpenCoreAsync(); }
    }
    public bool IsCurrentFrame(long version) { lock (_gate) return !_disposed && _version == version; }
    private async Task OpenCoreAsync()
    {
        using var probe = Start("ffprobe", ["-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi",
            "-show_entries", "format=duration:stream=codec_type", "-of", "json", _path]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var kill = deadline.Token.Register(() => Kill(probe));
        var error = probe.StandardError.ReadToEndAsync(deadline.Token);
        string json = await probe.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
        await probe.WaitForExitAsync(deadline.Token).ConfigureAwait(false); await error.ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (probe.ExitCode != 0 || !document.RootElement.TryGetProperty("format", out var format) ||
            !format.TryGetProperty("duration", out var duration) || duration.ValueKind != JsonValueKind.String ||
            !double.TryParse(duration.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds >= long.MaxValue / 1000d)
            throw new InvalidDataException("Video duration is unavailable.");
        Duration = checked((long)(seconds * 1000));
        if (document.RootElement.TryGetProperty("streams", out var streams))
            foreach (var stream in streams.EnumerateArray())
                if (stream.TryGetProperty("codec_type", out var kind) && kind.GetString() == "audio") HasAudio = true;
        lock (_gate)
        {
            if (_disposed) return;
            _run = Task.Run(RunAsync);
        }
    }
    public void Play()
    {
        lock (_gate) { if (_disposed) return; _playing = true; Wake(); }
        Changed?.Invoke(0, 0);
    }
    public void Pause()
    {
        lock (_gate) { if (_disposed) return; _playing = false; }
        Changed?.Invoke(1, 0);
    }
    public void Seek(long milliseconds)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _seek = Math.Clamp(milliseconds, 0, Math.Max(0, Duration - 1));
            _version++;
            _decode?.Cancel(); Wake();
        }
    }
    private void Wake() { if (_wake.CurrentCount == 0) { try { _wake.Release(); } catch (SemaphoreFullException) { } } }
    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            using var decode = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            long offset, version;
            lock (_gate) { _decode = decode; offset = _seek; version = _version; }
            try { await DecodeAsync(offset, version, decode.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (decode.IsCancellationRequested) { }
            catch (Exception failure) when (failure is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { Changed?.Invoke(10, failure.HResult); return; }
            finally { lock (_gate) _decode = null; }
            if (decode.IsCancellationRequested) continue;
            lock (_gate) { if (_version != version) continue; _playing = false; }
            Changed?.Invoke(11, 0);
            while (!_stop.IsCancellationRequested)
            {
                lock (_gate) { if (_version != version) break; }
                await _wake.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
        }
    }
    private async Task DecodeAsync(long offset, long version, CancellationToken token)
    {
        using var process = Start("ffmpeg", ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi",
            "-ss", (offset / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", _path, "-an", "-vf",
            "fps=30,scale=640:360:force_original_aspect_ratio=decrease,pad=640:360:(ow-iw)/2:(oh-ih)/2", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"]);
        using var kill = token.Register(() => Kill(process));
        var error = process.StandardError.ReadToEndAsync(token);
        using var audioStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task audio = HasAudio ? DecodeAudioAsync(offset, audioStop.Token) : Task.CompletedTask;
        bool first = true; long frameIndex = 0;
        try
        {
            var buffer = new byte[Width * Height * 4];
            while (true)
            {
                int read = 0;
                while (read < buffer.Length)
                {
                    int count = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(read), token).ConfigureAwait(false);
                    if (count == 0) break; read += count;
                }
                if (read == 0) break;
                if (read != buffer.Length) throw new InvalidDataException("Incomplete video frame.");
                if (!first)
                {
                    if (audio.IsFaulted) await audio.ConfigureAwait(false);
                    while (!IsPlaying) await _wake.WaitAsync(token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(1d / 30), token).ConfigureAwait(false);
                    while (!IsPlaying) await _wake.WaitAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                lock (_gate) { if (_version != version) return; }
                Interlocked.Exchange(ref _position, Math.Min(Duration, offset + frameIndex * 1000 / 30));
                await _frame(buffer, version).ConfigureAwait(false);
                if (first) { first = false; Changed?.Invoke(6, 0); }
                frameIndex++;
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false); await error.ConfigureAwait(false);
            if (process.ExitCode != 0 || first) throw new InvalidDataException("Video decoder produced no playable frames.");
            Interlocked.Exchange(ref _position, Duration);
            audioStop.Cancel();
            try { await audio.ConfigureAwait(false); } catch (OperationCanceledException) when (audioStop.IsCancellationRequested) { }
        }
        finally
        {
            audioStop.Cancel();
            Kill(process); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await audio.ConfigureAwait(false); } catch (OperationCanceledException) when (audioStop.IsCancellationRequested) { }
            try { await error.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
    private async Task DecodeAudioAsync(long offset, CancellationToken token)
    {
        while (!IsPlaying) await Task.Delay(10, token).ConfigureAwait(false);
        WindowsPcmOutput output;
        try { output = new WindowsPcmOutput(); }
        catch (IOException unavailable) { AudioOutputUnavailable = true; Changed?.Invoke(12, unavailable.HResult); return; }
        using var audioOutput = output;
        using var process = Start("ffmpeg", ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi",
            "-ss", (offset / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", _path,
            "-vn", "-ac", "2", "-ar", "48000", "-f", "s16le", "pipe:1"]);
        using var kill = token.Register(() => Kill(process));
        var error = process.StandardError.ReadToEndAsync(token);
        try
        {
            var buffer = new byte[7680]; long played = 0;
            while (true)
            {
                int count = 0;
                while (count < buffer.Length)
                {
                    int read = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
                    if (read == 0) break; count += read;
                }
                if (count == 0) break;
                while (!IsPlaying || offset + played / 192 > Position + 40) await Task.Delay(5, token).ConfigureAwait(false);
                await output.WriteAsync(buffer, count, () => IsPlaying, () => IsMuted, token).ConfigureAwait(false);
                played += count; AudioBytesWritten += count;
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false); await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("Audio decoder failed.");
        }
        finally
        {
            Kill(process); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await error.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
    internal static Process Start(string tool, string[] arguments)
    {
        string executable = tool + ".exe";
        string? path = null;
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (File.Exists(Path.Combine(folder.Trim('"'), executable))) { path = Path.Combine(folder.Trim('"'), executable); break; }
        if (path is null) throw new FileNotFoundException($"Install {executable} and add it to PATH.", executable);
        var start = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Could not start installed video decoder.");
    }
    private static void Kill(Process process) { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } }
    public async ValueTask DisposeAsync()
    {
        Task opening;
        lock (_gate)
        {
            if (_disposed) return; _disposed = true; _stop.Cancel(); _decode?.Cancel(); Wake(); opening = _opening;
        }
        try { await opening.ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OverflowException) { }
        try { await _run.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _source.Dispose(); _stop.Dispose(); _wake.Dispose();
    }
}
