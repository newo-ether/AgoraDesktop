using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class McpClient
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> stdioPending = new();
    private readonly SemaphoreSlim stdioWrites = new(1, 1);
    private readonly SemaphoreSlim stdioClose = new(1, 1);
    private Process? stdioProcess;
    private CancellationTokenSource? stdioLifetime;
    private Task? stdioReader;
    private Task? stdioErrors;

    private async Task EnsureStdioAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stdioProcess is { HasExited: false } && stdioReader is { IsCompleted: false }) return;
        await CloseStdioAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(configuration.Command!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = configuration.WorkingDirectory ?? Path.GetDirectoryName(configuration.Command!)!
        };
        // Do not copy the host's API keys or unrelated session credentials into a tool process.
        var inherited = start.Environment.ToArray();
        start.Environment.Clear();
        foreach (var pair in inherited)
            if (new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PATHEXT", "COMSPEC" }
                .Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) start.Environment[pair.Key] = pair.Value;
        foreach (string argument in configuration.Arguments) start.ArgumentList.Add(argument);
        foreach (var pair in configuration.Environment) start.Environment[pair.Key] = pair.Value;
        var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new IOException("MCP process did not start."); }
        catch { process.Dispose(); throw; }
        stdioProcess = process;
        stdioLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        stdioReader = ReadStdioAsync(process, stdioLifetime.Token);
        stdioErrors = DrainStderrAsync(process, stdioLifetime.Token);
    }

    private async Task ReadStdioAsync(Process process, CancellationToken token)
    {
        Exception failure = new IOException("MCP process output ended.");
        try
        {
            var buffer = new char[4096];
            var line = new StringBuilder();
            while (true)
            {
                int count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) break;
                for (int index = 0; index < count; index++)
                {
                    char value = buffer[index];
                    if (value != '\n')
                    {
                        if (line.Length >= 8 * 1024 * 1024) throw new InvalidDataException("MCP stdio message exceeds the limit.");
                        line.Append(value); continue;
                    }
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    using var document = JsonDocument.Parse(line.ToString()); line.Clear();
                    var message = document.RootElement;
                    if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("jsonrpc", out var rpc) || rpc.GetString() != "2.0")
                        throw new InvalidDataException("Invalid MCP stdio envelope.");
                    if (message.TryGetProperty("method", out var method))
                    {
                        if (message.TryGetProperty("id", out var requestId))
                        {
                            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(requestId.GetRawText()) };
                            if (method.GetString() == "ping") response["result"] = new JsonObject();
                            else response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Client method not supported." };
                            await WriteStdioAsync(process, response, token).ConfigureAwait(false);
                        }
                        continue;
                    }
                    if (!message.TryGetProperty("id", out var id) || !id.TryGetInt64(out long number) || !stdioPending.TryRemove(number, out var waiter))
                        throw new InvalidDataException("MCP stdio response identity is not pending.");
                    waiter.TrySetResult(message.Clone());
                }
            }
            if (line.Length != 0) failure = new InvalidDataException("MCP stdio ended with an incomplete message.");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            initialized = false;
            foreach (var pair in stdioPending.ToArray())
                if (stdioPending.TryRemove(pair.Key, out var waiter)) waiter.TrySetException(failure);
            // A broken stdout session cannot leave an idle owned server running.
            if (!token.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static async Task DrainStderrAsync(Process process, CancellationToken token)
    {
        try
        {
            var buffer = new char[4096];
            while (await process.StandardError.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task WriteStdioAsync(Process process, JsonObject envelope, CancellationToken token)
    {
        string text = envelope.ToJsonString();
        if (Encoding.UTF8.GetByteCount(text) > 8 * 1024 * 1024) throw new InvalidDataException("MCP stdio request exceeds the limit.");
        await stdioWrites.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteLineAsync(text.AsMemory(), token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
        }
        finally { stdioWrites.Release(); }
    }

    private async Task<JsonElement?> SendStdioAsync(JsonObject envelope, long? id, CancellationToken token)
    {
        var process = stdioProcess ?? throw new IOException("MCP process is not connected.");
        if (process.HasExited || stdioReader!.IsCompleted) throw new IOException("MCP process session ended.");
        TaskCompletionSource<JsonElement>? waiter = null;
        if (id is not null)
        {
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!stdioPending.TryAdd(id.Value, waiter)) throw new InvalidOperationException("Duplicate MCP request identity.");
        }
        try
        {
            await WriteStdioAsync(process, envelope, token).ConfigureAwait(false);
            return waiter is null ? null : await waiter.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            await CloseStdioAsync().ConfigureAwait(false);
            throw;
        }
        finally { if (id is not null) stdioPending.TryRemove(id.Value, out _); }
    }

    private async Task CloseStdioAsync()
    {
        await stdioClose.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stdioProcess is not { } process) return;
            initialized = false;
            process.StandardInput.Close();
            if (stdioLifetime is not null) await stdioLifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            if (stdioReader is not null) await stdioReader.ConfigureAwait(false);
            if (stdioErrors is not null) await stdioErrors.ConfigureAwait(false);
            process.Dispose(); stdioLifetime?.Dispose();
            stdioProcess = null; stdioReader = null; stdioErrors = null; stdioLifetime = null;
        }
        finally { stdioClose.Release(); }
    }
}
