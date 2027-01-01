using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Execution.Sync.Wire;

namespace Agora.Runtime.Tests.Sync;

// Two isolated SQLite stores and the real signed inventory protocol, after transport setup.
// The second .NET peer plays the phone's send-first role. Neither peer starts a service.
internal sealed class PeerPageLab : IDisposable
{
    private readonly PeerIdentity desktop, peer;
    internal readonly SqliteConversationStore Store;
    private readonly SqliteConversationStore replica;
    internal readonly string[] Roots;
    internal string Pair => desktop.Pair;
    internal readonly string PathName;

    internal PeerPageLab(int count, int runs)
    {
        using var host = new PeerIdentity(PeerIdentity.Create("127.0.0.1").Item1);
        using var guest = new PeerIdentity(PeerIdentity.Create("127.0.0.1").Item1);
        var invite = host.Invitation(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120);
        var nonce = PeerIdentity.Random();
        var proof = guest.Sign(Domain("join", Hash(Pack(invite)), guest.Keys, nonce));
        desktop = new(host.Join(invite, [3, invite[3], guest.Keys, nonce, proof]).Profile);
        peer = new(guest.Profile with { Owner = host.Profile.Owner, Roster = desktop.Profile.Roster, PhoneKeys = Pack(host.Keys) });
        PathName = SqliteStorageSchemaTests.DatabasePath();
        Roots = Enumerable.Range(1, count).Select(i => i.ToString("x64")).ToArray();
        using (var seed = new SqliteConversationStore(PathName))
        {
            int index = count;
            foreach (string root in Roots)
            {
                var history = new List<SyncRun>();
                var messages = new List<SyncMessage>();
                for (int j = 1; j <= runs; j++)
                {
                    string run = (++index).ToString("x64"), row = (++index).ToString("x64");
                    history.Add(new(run, history.LastOrDefault()?.Id, 2, j, j + 1));
                    messages.Add(new(row, messages.LastOrDefault()?.Id, run, 0, 0, 4, j, "fixture", null, "{}"));
                }
                Assert.True(seed.ApplySync(Pair, new SyncChat(root, "Bench", history, messages, true, [])));
            }
        }
        // Copy only the closed, task-private fixture. No external app paths are accepted.
        var copy = SqliteStorageSchemaTests.DatabasePath();
        File.Copy(PathName, copy);
        Store = new(PathName);
        replica = new(copy);
    }

    internal sealed record Sample(double Ms, double WaitMs, int Acks, int Checks, int Exports, int Applies);

    internal async Task<Sample> Page(bool legacy = false, bool settle = false, int delayMs = 0, int? count = null,
        string? pending = null, bool replay = false, bool revoked = false)
    {
        var roots = Roots.Take(count ?? Roots.Length).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start(1);
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync((IPEndPoint)socket.LocalEndpoint, ct);
        using var server = await socket.AcceptTcpClientAsync(ct);
        server.NoDelay = true;
        var left = new ReceiptStream(server.GetStream(), delayMs);
        var right = new ReceiptStream(client.GetStream(), delayMs);
        int checks = 0, exports = 0, applies = 0, blocked = 0;
        var inventory = new PeerInventory();
        var other = new PeerInventory();
        var access = Store.SyncProofs;
        var remote = replica.SyncProofs;
        bool Active(string key)
        {
            checks++;
            return legacy
                ? Store.SyncConversationId(Pair, key) is { } id && Store.ReadGeneratingConversations().Contains(id)
                : access.GenerationActive(Pair, key) == true;
        }
        bool Allowed(string key) => Store.SyncConversationId(Pair, key) != null;
        bool Shared(string key) => replica.SyncConversationId(Pair, key) != null;
        SyncChat? Export(string key) { exports++; return Store.ExportSyncRoot(Pair, key, null, true); }
        SyncChat? Mirror(string key) { exports++; return replica.ExportSyncRoot(Pair, key, null, true); }
        var localProtocol = new PeerProtocol(desktop, left, ct,
            progress: (key, status) =>
            {
                if (key == pending && status == (revoked ? "Sync blocked" : "Generation active")) blocked++;
            },
            cached: Export, canReceiveFull: k => Store.CanSyncRoot(Pair, k) && Store.CanReceiveFull(Pair, k),
            inventory: inventory, generationActive: Active, proofs: new(access, Pair));
        var remoteProtocol = new PeerProtocol(peer, right, ct, cached: Mirror,
            canReceiveFull: k => replica.CanSyncRoot(Pair, k) && replica.CanReceiveFull(Pair, k),
            inventory: other, generationActive: k => remote.GenerationActive(Pair, k) == true, proofs: new(remote, Pair));
        if (replay && pending != null)
            inventory.Receipts[pending] = remote.Read(Pair, pending)![64..128];

        async Task ToDesktop()
        {
            var sending = remoteProtocol.SendChats(roots, Mirror, Shared, _ => "Sync blocked");
            var receiving = localProtocol.ReceiveChats(chat =>
            {
                applies++;
                Store.ApplySync(Pair, chat, true);
                return true;
            }, inventory.Receipts, Allowed);
            var results = await Task.WhenAll(sending, receiving);
            Assert.All(results, ok => Assert.Equal(pending == null, ok));
        }
        async Task FromDesktop()
        {
            var sending = localProtocol.SendChats(roots, Export, Allowed, k =>
                access.GenerationActive(Pair, k) == false ? "Sync blocked" : "Some chats pending");
            var receiving = remoteProtocol.ReceiveChats(chat =>
            {
                applies++;
                replica.ApplySync(Pair, chat, true);
                return true;
            }, other.Receipts, Shared);
            var results = await Task.WhenAll(sending, receiving);
            Assert.Equal(pending == null, results[0]);
            Assert.True(results[1]);
        }
        var clock = Stopwatch.StartNew();
        await ToDesktop();
        await FromDesktop();
        // Each side must have received before it can seal a matching sent offer.
        if (settle) await ToDesktop();
        Assert.Equal(pending == null ? 0 : revoked ? 1 : 2, blocked);
        clock.Stop();
        return new(clock.Elapsed.TotalMilliseconds, left.WaitMs + right.WaitMs, left.Acks + right.Acks, checks, exports, applies);
    }

    // Wire.Write emits a length prefix, then a CBOR body. On proof hits the only [7, ...]
    // frames are signed ACKs. Delay one complete response per root, never each byte/write.
    private sealed class ReceiptStream(Stream stream, int delayMs) : Stream
    {
        internal int Acks;
        internal double WaitMs;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            if (bytes.Length > 4 && bytes.Span[0] == 0x82 && bytes.Span[1] == 7)
            {
                Acks++;
                if (delayMs > 0)
                {
                    long start = Stopwatch.GetTimestamp();
                    await Task.Delay(delayMs, ct);
                    WaitMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
            }
            await stream.WriteAsync(bytes, ct);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => stream.ReadAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => stream.FlushAsync(ct);
        public override void Flush() => stream.Flush();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] b, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] b, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        replica.Dispose();
        Store.Dispose();
        desktop.Dispose();
        peer.Dispose();
    }
}
