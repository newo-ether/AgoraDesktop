using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Agora.Execution;

/// <summary>
/// WebUiTlsFront: Kestrel terminates TLS itself, but one public port also has to answer plain
/// HTTP so the browser gets a redirect instead of a dropped connection. This front owns the
/// public port, reads the first byte of every connection and relays it to the loopback TLS
/// backend when it is a TLS handshake record, or to the loopback plain backend otherwise.
/// The relay is byte-for-byte, so HTTP keep-alive and WebSocket upgrades pass through unchanged.
/// </summary>
internal sealed class WebUiTlsFront : IDisposable
{
    private const int TlsHandshakeRecord = 0x16;
    private const int Backlog = 50;
    private const int HandshakeTimeoutMillis = 10_000;
    private const int ConnectTimeoutMillis = 5_000;
    private const int BufferBytes = 16 * 1024;

    private readonly Socket listener;
    private readonly int tlsBackendPort;
    private readonly int plainBackendPort;
    private readonly CancellationTokenSource closing = new();
    private readonly ConcurrentDictionary<Socket, byte> open = new();
    private volatile bool closed;

    /// <summary>The bound port; equals the requested one unless it was 0.</summary>
    public int LocalPort { get; }

    public WebUiTlsFront(IPAddress bind, int publicPort, int tlsBackendPort, int plainBackendPort)
    {
        this.tlsBackendPort = tlsBackendPort;
        this.plainBackendPort = plainBackendPort;
        var socket = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            socket.Bind(new IPEndPoint(bind, publicPort));
            socket.Listen(Backlog);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        listener = socket;
        LocalPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!closed)
        {
            Socket client;
            try { client = await listener.AcceptAsync(closing.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                if (closed) return;
                continue;
            }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(Socket client)
    {
        Socket? backend = null;
        open.TryAdd(client, 0);
        try
        {
            client.NoDelay = true;
            // A client that sends nothing, or never finishes the handshake, is dropped.
            var first = new byte[1];
            int read;
            using (var timeout = new CancellationTokenSource(HandshakeTimeoutMillis))
            {
                try { read = await client.ReceiveAsync(first, SocketFlags.None, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            if (read <= 0) return;
            backend = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            open.TryAdd(backend, 0);
            var target = first[0] == TlsHandshakeRecord ? tlsBackendPort : plainBackendPort;
            using (var connect = new CancellationTokenSource(ConnectTimeoutMillis))
            {
                await backend.ConnectAsync(new IPEndPoint(IPAddress.Loopback, target), connect.Token).ConfigureAwait(false);
            }
            await backend.SendAsync(first.AsMemory(0, 1), SocketFlags.None, closing.Token).ConfigureAwait(false);
            // Runs both directions until either ends: Kestrel closes idle keep-alive connections
            // itself, and a closed browser tab ends the upstream side.
            var upstream = PumpAsync(client, backend);
            var downstream = PumpAsync(backend, client);
            await Task.WhenAny(upstream, downstream).ConfigureAwait(false);
            CloseQuietly(client, backend);
            await Task.WhenAll(upstream, downstream).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            CloseQuietly(client, backend);
            open.TryRemove(client, out _);
            if (backend is not null) open.TryRemove(backend, out _);
        }
    }

    /// <summary>Copies source to sink until it ends or either side closes.</summary>
    private static async Task PumpAsync(Socket source, Socket sink)
    {
        var buffer = new byte[BufferBytes];
        try
        {
            while (true)
            {
                int read = await source.ReceiveAsync(buffer, SocketFlags.None).ConfigureAwait(false);
                if (read <= 0) return;
                await sink.SendAsync(buffer.AsMemory(0, read), SocketFlags.None).ConfigureAwait(false);
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static void CloseQuietly(params Socket?[] sockets)
    {
        foreach (var socket in sockets)
        {
            if (socket is null) continue;
            try { socket.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        closed = true;
        try { listener.Dispose(); }
        catch (ObjectDisposedException) { }
        foreach (var socket in open.Keys) CloseQuietly(socket);
        open.Clear();
        try { closing.Cancel(); }
        catch (ObjectDisposedException) { }
        closing.Dispose();
    }
}
