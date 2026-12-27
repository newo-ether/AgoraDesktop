using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agora.Storage;

namespace Agora.Execution;

// Runs installed media utilities without a shell or automatic package installation.
public static class NativeDraftMediaProcessor
{
    private const long FileLimit = 20 * 1024 * 1024;
    private const long TotalLimit = 512 * 1024 * 1024;
    public static string FileType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" => "image",
        ".pdf" => "pdf",
        ".mp4" or ".mkv" or ".webm" or ".mov" or ".avi" or ".m4v" or ".3gp" => "video",
        _ => "file"
    };
    public static int DefaultFrameCount(long durationMs) => durationMs switch
    {
        < 10_000 => 3, < 30_000 => 5, < 60_000 => 8,
        _ => (int)Math.Clamp(durationMs / 5000, 2, int.MaxValue)
    };

    public static async Task<DraftAttachment> PrepareAsync(DraftAttachment item, CancellationToken token)
        => await PrepareAsync(item, token, new ModelImagePolicy()).ConfigureAwait(false);

    internal static async Task<DraftAttachment> PrepareAsync(DraftAttachment item, CancellationToken token, ModelImagePolicy policy)
    {
        string edge = policy.Edge.ToString(CultureInfo.InvariantCulture);
        string Publish(string path)
        {
            CheckArtifact(path, 0);
            var artifact = policy.Prepare(File.ReadAllBytes(path));
            var prepared = Path.ChangeExtension(path, artifact.Extension);
            File.WriteAllBytes(prepared, artifact.Bytes);
            if (prepared != path) File.Delete(path);
            return prepared;
        }
        if (!File.Exists(item.StagedPath) || new FileInfo(item.StagedPath).Length > FileLimit)
            throw new InvalidDataException("Staged media is missing or exceeds20MiB.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        token = deadline.Token;
        string directory = Path.Combine(Path.GetDirectoryName(item.StagedPath)!, "prepared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CheckSpace(directory);
            if (item.Type == "pdf")
            {
                string info = await RunAsync("pdfinfo", [item.StagedPath], directory, token).ConfigureAwait(false);
                var match = Regex.Match(info, @"(?m)^Pages:\s*(\d+)\s*$", RegexOptions.CultureInvariant);
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int pages) || pages < 1)
                    throw new InvalidDataException("PDF page count is unavailable.");
                var previews = new List<string>(); long total = 0;
                for (int page = 1; page <= pages; page++)
                {
                    token.ThrowIfCancellationRequested(); CheckSpace(directory);
                    string prefix = Path.Combine(directory, "page-" + page.ToString(CultureInfo.InvariantCulture));
                    await RunAsync("pdftoppm", ["-f", page.ToString(CultureInfo.InvariantCulture), "-l", page.ToString(CultureInfo.InvariantCulture),
                        "-singlefile", "-scale-to", edge, "-png", item.StagedPath, prefix], directory, token).ConfigureAwait(false);
                    string path = Publish(prefix + ".png"); total = CheckArtifact(path, total); previews.Add(path);
                }
                return item with { State = "selecting", Error = null, Path = previews[0], PageCount = pages, Previews = previews.ToArray(), Artifacts = null };
            }
            if (item.Type != "video") throw new ArgumentException("Unsupported media type.");
            string json = await RunAsync("ffprobe", ["-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi", "-show_entries", "format=duration", "-of", "json", item.StagedPath], directory, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!double.TryParse(document.RootElement.GetProperty("format").GetProperty("duration").GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds <= 0 || seconds > long.MaxValue / 1000d)
                throw new InvalidDataException("Video duration is unavailable.");
            long duration = checked((long)(seconds * 1000));
            bool extract = item.FrameCount is >= 2 && item.IntervalMs is >= 0;
            int count = extract ? item.FrameCount!.Value : 1;
            var frames = new List<string>(); long bytes = 0;
            for (int index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested(); CheckSpace(directory);
                long position = extract ? (long)Math.Min((double)index * item.IntervalMs!.Value, Math.Max(0, duration - 1)) : 0;
                string path = Path.Combine(directory, "frame-" + index.ToString(CultureInfo.InvariantCulture) + ".png");
                await RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi", "-ss", (position / 1000d).ToString("0.###", CultureInfo.InvariantCulture),
                    "-i", item.StagedPath, "-frames:v", "1", "-vf", $"scale=min({edge}\\,iw):min({edge}\\,ih):force_original_aspect_ratio=decrease", "-y", path], directory, token).ConfigureAwait(false);
                path = Publish(path); bytes = CheckArtifact(path, bytes); frames.Add(path);
            }
            return item with { State = extract ? "ready" : "selecting", Error = null, Path = frames[0], DurationMs = duration,
                Previews = frames.ToArray(), Artifacts = extract ? frames.ToArray() : null };
        }
        catch { Directory.Delete(directory, true); throw; }
    }

    private static long CheckArtifact(string path, long total)
    {
        long size = new FileInfo(path).Length;
        if (size == 0 || size > FileLimit || total + size > TotalLimit) throw new InvalidDataException("Prepared media exceeds its size budget.");
        return total + size;
    }
    private static void CheckSpace(string directory)
    {
        if (new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < 32 * 1024 * 1024)
            throw new IOException("Not enough free space to prepare media.");
    }
    private static string Resolve(string tool)
    {
        string executable = ExecutionPlatform.Current.Executable(tool);
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string root = folder.Trim('"');
            if (!Path.IsPathFullyQualified(root)) continue;
            string path = Path.Combine(root, executable);
            if (File.Exists(path)) return path;
        }
        throw new NotSupportedException("Required installed media utility is unavailable: " + tool);
    }
    private static async Task<string> RunAsync(string tool, string[] arguments, string directory, CancellationToken token)
    {
        var start = new ProcessStartInfo(Resolve(tool)) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MIKTEX_ENABLE_INSTALLER"] = "0";
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start media utility.");
        using var cancellation = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var output = ReadBoundedAsync(process.StandardOutput, token);
        var error = ReadBoundedAsync(process.StandardError, token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string result = await output.ConfigureAwait(false); await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException(tool + " could not process this attachment.");
            return result;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await Task.WhenAll(output, error).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var text = new System.Text.StringBuilder(); var buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            if (text.Length < 65536) text.Append(buffer, 0, Math.Min(count, 65536 - text.Length));
        return text.ToString();
    }
}
