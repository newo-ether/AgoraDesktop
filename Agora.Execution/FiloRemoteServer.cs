using System.Buffers;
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

    // Only the interactive shell opts in to following installer changes.
    // This also picks up atomic replacements, missed watcher events and repair.
    public static IAsyncDisposable Watch(DesktopRuntime runtime) => new Installation(runtime.Paths.Root, () => new FiloSession(runtime));

    private sealed class Installation : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task monitor;
        internal Installation(string root, Func<FiloSession> connect) => monitor = Task.Run(() => MonitorAsync(root, connect, stop.Token));

        private static async Task MonitorAsync(string root, Func<FiloSession> connect, CancellationToken stop)
        {
            FiloRemoteServer? active = null;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                do
                {
                    if (active != null && !active.StillEnabled())
                    {
                        var previous = active;
                        active = null;
                        await previous.DisposeAsync();
                    }
                    active ??= TryStart(root, connect);
                } while (await timer.WaitForNextTickAsync(stop));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { if (active != null) await active.DisposeAsync(); }
        }

        public async ValueTask DisposeAsync()
        {
            try { await stop.CancelAsync(); }
            finally
            {
                try { await monitor; }
                finally { stop.Dispose(); }
            }
        }
    }

    private bool StillEnabled()
    {
        try
        {
            using var file = ExecutionPlatform.Current.OpenFiloKey(path);
            if (file.Length != key.Length) return false;
            Span<byte> actual = stackalloc byte[32];
            file.ReadExactly(actual);
            return CryptographicOperations.FixedTimeEquals(key, actual);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public static FiloRemoteServer? TryStart(DesktopRuntime runtime) =>
        TryStart(runtime.Paths.Root, () => new FiloSession(runtime));

    private static FiloRemoteServer? TryStart(string root, Func<FiloSession> connect)
    {
        var path = Path.Combine(root, "filo-remote.key");
        try
        {
            if (!File.Exists(path)) return null;
            using var file = ExecutionPlatform.Current.OpenFiloKey(path);
            if (file.Length != 32) return null;
            var key = new byte[32];
            file.ReadExactly(key);
            var session = connect();
            try { return new FiloRemoteServer(session, key, path); }
            catch { session.Dispose(); CryptographicOperations.ZeroMemory(key); throw; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal FiloRemoteServer(FiloSession session, byte[] key, string path)
    {
        this.path = path;
        this.key = key;
        this.session = session;
        pipe = ExecutionPlatform.Current.FiloEndpoint("agora-filo-" + Convert.ToHexStringLower(SHA256.HashData(key)));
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
                if (!CryptographicOperations.FixedTimeEquals(response, HMACSHA256.HashData(key, (byte[])[1, .. nonce])) ||
                    !StillEnabled()) continue;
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
                if (!StillEnabled()) continue;
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("op", out var operation) &&
                    operation.ValueKind == JsonValueKind.String && operation.GetString() == "attachment")
                {
                    Stream content;
                    try { content = session.OpenAttachment(json.RootElement); }
                    catch (Exception) { continue; }
                    await using (content)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(90));
                        await WriteAttachmentAsync(content, stream, StillEnabled, ct);
                    }
                    continue;
                }
                byte[] data;
                try
                {
                    var result = await session.DispatchAsync(json.RootElement, token, StillEnabled);
                    data = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
                }
                catch (Exception) { data = "{\"refused\":true}"u8.ToArray(); }
                if (data.Length > 8 * 1024 * 1024 || !StillEnabled()) continue;
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await WriteReplyAsync(stream, data, ct);
            }
            catch (OperationCanceledException) { }
            catch (System.Net.Sockets.SocketException) { if (!token.IsCancellationRequested) await Task.Delay(250); }
            catch (IOException) { if (!token.IsCancellationRequested) await Task.Delay(250); }
            catch (UnauthorizedAccessException) { if (!token.IsCancellationRequested) await Task.Delay(250); }
            catch (JsonException) { }
        }
    }

    internal static async Task WriteAttachmentAsync(Stream content, Stream stream, Func<bool> stillEnabled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!stillEnabled()) return;
        long size = content.Length;
        await WriteReplyAsync(stream, JsonSerializer.SerializeToUtf8Bytes(new { size }), token);
        // The installation can change while a slow client reads the previous
        // block. End the pipe without sending the next block on revocation.
        const int blockSize = 256 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(size, blockSize));
        try
        {
            while (size > 0)
            {
                var block = buffer.AsMemory(0, (int)Math.Min(size, blockSize));
                await content.ReadExactlyAsync(block, token);
                token.ThrowIfCancellationRequested();
                if (!stillEnabled()) return;
                await stream.WriteAsync(block, token);
                size -= block.Length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task WriteReplyAsync(Stream stream, byte[] data, CancellationToken token)
    {
        byte[] size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
        await stream.WriteAsync(size, token);
        await stream.WriteAsync(data, token);
    }

    public async ValueTask DisposeAsync()
    {
        try { await lifetime.CancelAsync(); }
        finally
        {
            try { await Task.WhenAll(listeners); }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                session.Dispose();
                lifetime.Dispose();
            }
        }
    }
}
