using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Agora.Runtime.Tests;

// Network-only fixture. Protocol decoding always uses Agora.Providers production code.
internal sealed class LoopbackProviderServer : IAsyncDisposable
{
    internal sealed record CapturedRequest(string Target, IReadOnlyDictionary<string, string> Headers, string Body);
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Channel<CapturedRequest> requests = Channel.CreateUnbounded<CapturedRequest>();
    private readonly Func<NetworkStream, CancellationToken, Task> respond;
    private readonly List<Task> connections = [];
    private readonly Task acceptLoop;
    private int requestCount;
    public Uri Endpoint { get; }
    public int RequestCount => Volatile.Read(ref requestCount);

    public LoopbackProviderServer(Func<NetworkStream, CancellationToken, Task> respond)
    {
        this.respond = respond;
        listener.Start();
        Endpoint = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/custom/chat/completions?synthetic=1");
        acceptLoop = AcceptAsync();
    }

    public async Task<CapturedRequest> NextRequestAsync(CancellationToken cancellationToken)
        => await requests.Reader.ReadAsync(cancellationToken);

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var socket = await listener.AcceptTcpClientAsync(shutdown.Token);
                connections.Add(HandleAsync(socket));
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (SocketException) when (shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (shutdown.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient socket)
    {
        using (socket)
        {
            var stream = socket.GetStream();
            var bytes = new List<byte>();
            var one = new byte[1];
            while (bytes.Count < 65_536)
            {
                if (await stream.ReadAsync(one, shutdown.Token) == 0) throw new IOException("Incomplete test request headers.");
                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10) break;
            }
            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1).Where(line => line.Contains(':')))
            {
                var colon = line.IndexOf(':');
                headers.Add(line[..colon], line[(colon + 1)..].Trim());
            }
            var length = headers.TryGetValue("Content-Length", out var count) ? int.Parse(count) : 0;
            if (length is < 0 or > 1_048_576) throw new IOException("Test request exceeds fixture limit.");
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, shutdown.Token);
            Interlocked.Increment(ref requestCount);
            await requests.Writer.WriteAsync(new(lines[0].Split(' ')[1], headers, Encoding.UTF8.GetString(body)), shutdown.Token);
            try { await respond(stream, shutdown.Token); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    public static async Task HeadersAsync(NetworkStream stream, CancellationToken cancellationToken,
        int status = 200, string contentType = "text/event-stream")
        => await WriteAsync(stream, $"HTTP/1.1 {status} Test\r\nContent-Type: {contentType}\r\nConnection: close\r\n\r\n", cancellationToken);

    public static async Task WriteAsync(NetworkStream stream, string text, CancellationToken cancellationToken, int fragment = int.MaxValue)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var offset = 0; offset < bytes.Length; offset += Math.Min(fragment, bytes.Length - offset))
            await stream.WriteAsync(bytes.AsMemory(offset, Math.Min(fragment, bytes.Length - offset)), cancellationToken);
    }

    public static async Task WaitForDisconnectAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var one = new byte[1];
        try
        {
            while (await stream.ReadAsync(one, cancellationToken) != 0) { }
        }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        try
        {
            // A just-accepted connection can still schedule the next accept. Let the
            // cancellable loop exit before stopping the listener it is about to use.
            try { await acceptLoop; }
            finally { listener.Stop(); }
            await Task.WhenAll(connections);
        }
        finally { shutdown.Dispose(); }
    }
}
