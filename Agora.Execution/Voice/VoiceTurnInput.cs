namespace Agora.Execution;

public sealed record VoiceTurnInput(string Transcript, byte[]? Jpeg);

internal sealed class VoiceAdmission
{
    public string? FramePath { get; private set; }
    public TaskCompletionSource<ExecutionRun?> Claim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task StageFrameAsync(byte[] jpeg, string root, Action<string> release, CancellationToken token)
    {
        // The frame encoder already produced a size-bounded JPEG. It is inline even if
        // ordinary images are configured as files, and never enters the attachment tray.
        if (jpeg.Length is < 4 or > 20 * 1024 * 1024 || jpeg[0] != 0xff || jpeg[1] != 0xd8 ||
            jpeg[^2] != 0xff || jpeg[^1] != 0xd9)
            throw new InvalidDataException("Invalid voice call frame.");
        var folder = Path.Combine(root, "media", "drafts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ready.jpg");
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
                await file.WriteAsync(jpeg, token).ConfigureAwait(false);
            FramePath = path;
        }
        catch
        {
            release(path);
            throw;
        }
    }
}
