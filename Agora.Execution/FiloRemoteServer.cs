using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agora.Execution;

// Opt-in capability shared only with the ordinary-user worker. No listener
// is started by import utilities, tests or other DesktopRuntime instances.
public sealed class FiloRemoteServer : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task[] listeners;
    private readonly FiloSession session;
    private readonly byte[] key;
    private readonly string path;
    private readonly string pipe;

    public static FiloRemoteServer? TryStart(DesktopRuntime runtime)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var path = Path.Combine(runtime.Paths.Root, "filo-remote.key");
        try
        {
            if (new FileInfo(path).Length != 32) return null;
            var key = File.ReadAllBytes(path);
            return key.Length == 32 ? new(runtime, key, path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private FiloRemoteServer(DesktopRuntime runtime, byte[] key, string path)
    {
        this.path = path;
        this.key = key;
        session = new(runtime);
        pipe = "agora-filo-" + Convert.ToHexStringLower(SHA256.HashData(key));
        listeners = Enumerable.Range(0, 4).Select(_ => Task.Run(ListenAsync)).ToArray();
    }

    private async Task ListenAsync()
    {
        var token = lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var stream = new NamedPipeServerStream(pipe, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await stream.WaitForConnectionAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var ct = timeout.Token;
                var nonce = RandomNumberGenerator.GetBytes(32);
                await stream.WriteAsync(nonce, ct);
                var response = new byte[32];
                await stream.ReadExactlyAsync(response, ct);
                if (new FileInfo(path).Length != key.Length) continue;
                var actual = await File.ReadAllBytesAsync(path, ct);
                if (!CryptographicOperations.FixedTimeEquals(response, HMACSHA256.HashData(key, (byte[])[1, .. nonce])) ||
                    !CryptographicOperations.FixedTimeEquals(key, actual)) continue;
                await stream.WriteAsync(HMACSHA256.HashData(key, (byte[])[2, .. nonce]), ct);
                var size = new byte[4];
                await stream.ReadExactlyAsync(size, ct);
                var length = BinaryPrimitives.ReadInt32LittleEndian(size);
                if (length is < 1 or > 1048576) continue;
                var bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, ct);
                // The handshake deadline must not expire while the native
                // runtime accepts a turn or performs context compaction.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                ct.ThrowIfCancellationRequested();
                using var json = JsonDocument.Parse(bytes);
                byte[] data;
                try
                {
                    var result = await session.DispatchAsync(json.RootElement, token);
                    data = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
                }
                catch (Exception) { data = "{\"refused\":true}"u8.ToArray(); }
                if (data.Length > 8 * 1024 * 1024) continue;
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
                await stream.WriteAsync(size, ct);
                await stream.WriteAsync(data, ct);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { if (!token.IsCancellationRequested) await Task.Delay(250); }
            catch (UnauthorizedAccessException) { if (!token.IsCancellationRequested) await Task.Delay(250); }
            catch (JsonException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await Task.WhenAll(listeners);
        session.Dispose();
        lifetime.Dispose();
        CryptographicOperations.ZeroMemory(key);
    }
}
