using System.Diagnostics;
using System.Text.Json;

namespace Agora.Execution;

// No ShellExecute, environment variables or argv for pairing material.
// A timed-out or invalid response tears down this helper, never a user's service.
internal static class TailcatHelper
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Process? child;
    private sealed record Reply(int Code, byte[]? Payload);

    internal static async Task<int> Call(string op, string value, int port, byte[]? nonce, byte[]? output = null)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (child == null || child.HasExited)
                {
                    child?.Dispose();
                    child = null;
                    if (op is "stop" or "path") return 0;
                    var path = Path.Combine(AppContext.BaseDirectory, "agora-tailcat");
                    child = Process.Start(new ProcessStartInfo(path)
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    }) ?? throw new IOException();
                    child.BeginErrorReadLine();
                }
                string command = JsonSerializer.Serialize(new { Op = op, Value = value, Port = port, Nonce = nonce });
                child.StandardInput.WriteLine(command);
                child.StandardInput.Flush();
                var line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                if (line == null || line.Length > 4096 || JsonSerializer.Deserialize<Reply>(line) is not { } reply)
                    throw new IOException();
                if (output != null)
                {
                    if (reply.Payload?.Length != output.Length) throw new IOException();
                    reply.Payload.CopyTo(output, 0);
                }
                return reply.Code;
            }
            catch (Exception e) when (e is IOException or TimeoutException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                try { if (child is { HasExited: false }) child.Kill(); }
                catch (Exception end) when (end is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                child?.Dispose();
                child = null;
                return 0;
            }
        }
        finally { Gate.Release(); }
    }
}
