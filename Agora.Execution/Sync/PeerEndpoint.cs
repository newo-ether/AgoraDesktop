using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agora.Execution.Sync;

internal class PeerTunnel
{
    internal virtual Task<int> Listen(string profile, int port, byte[] nonce, byte[] output) =>
        Tailcat.AgoraListen(profile, port, nonce, output);
    internal virtual void Stop(byte[] key) => Tailcat.AgoraStop(key);
}

internal sealed class PeerEndpoint : IDisposable
{
    private readonly TcpListener listener;
    private byte[]? secret;
    private PeerTunnel? tunnel;
    internal string? Profile { get; private set; }
    internal string? Address { get; private set; }

    private PeerEndpoint(IPAddress ip, int port)
    {
        listener = new TcpListener(ip, port) { ExclusiveAddressUse = true };
        listener.Start(4);
    }

    internal static async Task<PeerEndpoint> Open(string host, string? profile, CancellationToken token, PeerTunnel? bridge = null)
    {
        if (host != "Tailcat")
        {
            var bind = PeerTarget.Parse(host, local: true);
            return new(IPAddress.Parse(bind.Host), bind.Port);
        }
        var endpoint = new PeerEndpoint(IPAddress.Loopback, 0) { tunnel = bridge ?? new PeerTunnel() };
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(32);
            var output = new byte[2048];
            int port = ((IPEndPoint)endpoint.listener.LocalEndpoint).Port;
            if (await Task.Run(() => endpoint.tunnel.Listen(profile ?? "", port, nonce, output), token) != 1)
                throw new IOException("Connection failed");
            endpoint.secret = nonce;
            token.ThrowIfCancellationRequested();
            var record = JsonSerializer.Deserialize<string[]>(output.AsSpan(0, Array.IndexOf(output, (byte)0)));
            if (record is not [string state, string address] || !Tailcat.Valid(address)) throw new InvalidDataException();
            endpoint.Profile = state;
            endpoint.Address = address;
            return endpoint;
        }
        catch { endpoint.Dispose(); throw; }
    }

    internal async ValueTask<TcpClient> AcceptTcpClientAsync(CancellationToken token)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(token);
            if (secret == null) return client;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(2000);
            try
            {
                var stream = client.GetStream();
                var candidate = new byte[32];
                await stream.ReadExactlyAsync(candidate, deadline.Token);
                if (CryptographicOperations.FixedTimeEquals(candidate, secret))
                {
                    await stream.WriteAsync(new byte[] { 1 }, deadline.Token);
                    return client;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
            client.Dispose();
            token.ThrowIfCancellationRequested();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref secret, null) is { } key) tunnel!.Stop(key);
        listener.Dispose();
    }
}
