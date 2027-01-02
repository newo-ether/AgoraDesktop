using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal sealed class PeerUpgradeRequired() : Exception("Update both devices to sync");

internal sealed class PeerProtocol(PeerIdentity identity, Stream stream, CancellationToken token,
    string? staging = null, Action<string, string>? progress = null,
    Func<string, SyncChat?>? cached = null, Func<string, bool>? canReceiveFull = null, PeerInventory? inventory = null,
    Func<string, bool>? generationActive = null, ReopenProof? proofs = null)
{
    private readonly byte[] local = identity.Id;
    private readonly byte[] remote = identity.RemoteId!;
    private readonly byte[] roster = identity.RosterId;
    private readonly byte[] owner = identity.Profile.Owner;

    internal static async Task<SslStream> Authenticate(Stream connection, PeerIdentity identity, bool pairing,
        CancellationToken ct, bool answers = false, bool routeOnly = false)
    {
        var alpn = new SslApplicationProtocol(pairing ? "agora-pair/1" : "agora-peer/1");
        List<SslApplicationProtocol> protocols = !pairing && answers ? [new("agora-peer/1+media"), alpn] : [alpn];
        if (routeOnly) protocols.Clear();
        if (!pairing) protocols.Add(PeerRoute.Protocol);
        var tls = new SslStream(connection, false, (_, cert, _, _) => pairing
            ? cert is null
            : cert is X509Certificate2 leaf && ValidPeer(leaf, Bytes(identity.Remote![2])));
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate,
                ClientCertificateRequired = !pairing,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = protocols,
                AllowRenegotiation = false,
                AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    RevocationMode = X509RevocationMode.NoCheck,
                    DisableCertificateDownloads = true
                }
            }, ct);
            Check(tls.SslProtocol == SslProtocols.Tls13 && protocols.Contains(tls.NegotiatedApplicationProtocol) &&
                (pairing || tls.IsMutuallyAuthenticated));
            return tls;
        }
        catch
        {
            tls.Dispose();
            throw;
        }
    }

    private static bool ValidPeer(X509Certificate2 leaf, byte[] pin)
    {
        using var key = leaf.GetECDsaPublicKey();
        if (key is null || key.KeySize != 256 || !Same(Hash(key.ExportSubjectPublicKeyInfo()), pin) ||
            leaf.NotBefore.ToUniversalTime() > DateTime.UtcNow || leaf.NotAfter.ToUniversalTime() < DateTime.UtcNow ||
            leaf.SignatureAlgorithm.Value != "1.2.840.10045.4.3.2" ||
            !leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(c => !c.CertificateAuthority) ||
            !leaf.Extensions.OfType<X509KeyUsageExtension>().Any(c => c.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature)) ||
            !leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(c =>
                c.EnhancedKeyUsages.OfType<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.2"))) return false;
        var cert = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(leaf.RawData);
        cert.Verify(cert.GetPublicKey());
        return true;
    }

    private Task Send(params object?[] fields) => Write(stream, fields, token);
    private Task<object?[]> Next() => Read(stream, token);

    internal async Task<byte[]?> AuthenticateSession(bool supportLibraries, bool requireLibraries)
    {
        var hello = ArrayOf(await Next(), 7);
        long version = Number(hello[1]);
        if (!(version == 5 && !requireLibraries || version == 6 && supportLibraries)) throw new PeerUpgradeRequired();
        Expect(hello, new object[] { 1, version, 0, owner, remote, Bytes(hello[5]), roster });
        object[] reply = [1, version, 1, owner, local, PeerIdentity.Random(), roster];
        await Send(reply);
        var session = Hash(Domain("session", hello, reply));
        var proof = ArrayOf(await Next(), 2);
        Expect(proof[0], 2);
        PeerIdentity.Verify(Bytes(identity.Remote![0]), Domain("proof", session, 0), Bytes(proof[1], 64));
        await Send(2, identity.Sign(Domain("proof", session, 1)));
        return version == 6 ? session : null;
    }

    private object[] Audience => new[] { local, remote }.OrderBy(Hex, StringComparer.Ordinal).Cast<object>().ToArray();
    private object[] Scope(byte[] root) => [2, root, roster, Array.Empty<object>(), Audience, false, Array.Empty<object>(), null!];
    private object[] End => [5, 0, null!, new object[] { roster }];
    private static object[] Want(byte[] a, byte[] b) =>
        [6, new[] { a, b }.OrderBy(Hex, StringComparer.Ordinal).Cast<object>().ToArray()];

    // One inventory per explicitly shared root. A repeated digest can use the cached durable receipt.
    internal async Task<bool> SendChats(IReadOnlyCollection<string> roots, Func<string, SyncChat?> read,
        Func<string, bool> allowed, Func<string, string> unavailable)
    {
        bool complete = roots.Count <= PeerInventory.PageSize;
        foreach (var key in (inventory ?? new PeerInventory()).Page(roots))
        {
            token.ThrowIfCancellationRequested();
            if (!allowed(key))
            {
                progress?.Invoke(key, unavailable(key));
                complete = false;
                continue;
            }
            if (generationActive?.Invoke(key) == true)
            {
                progress?.Invoke(key, "Generation active");
                complete = false;
                continue;
            }
            var prior = proofs?.Read(key);
            object?[]? requestedHeaders = null;
            if (prior != null)
            {
                var oldScope = Convert.FromHexString(prior[..64]);
                var oldEdit = Convert.FromHexString(prior[64..128]);
                var bytes = Convert.FromHexString(key);
                await Send(5, 1, bytes, new object[] { oldScope });
                await Send(5, 3, bytes, new object[] { oldEdit });
                requestedHeaders = await Next();
                if (Number(requestedHeaders[0]) != 6)
                {
                    if (!Receipt(requestedHeaders, key, oldEdit, false) || !allowed(key) || proofs?.Read(key) != prior)
                        complete = false;
                    else progress?.Invoke(key, "Synced");
                    continue;
                }
                Expect(requestedHeaders, Want(oldScope, oldEdit));
            }
            var fence = proofs?.Arm(key);
            var chat = read(key);
            if (prior != null) Check(chat != null && allowed(key));
            if (chat is null) { progress?.Invoke(key, unavailable(key)); complete = false; continue; }
            if (!allowed(chat.Root)) { complete = false; continue; }
            byte[] payload;
            RunJournal journal;
            var checkpoint = new RunCheckpoint(staging, chat.Root, sent: true);
            try
            {
                journal = RunJournal.Capture(chat, checkpoint);
                payload = journal.Manifest();
            }
            catch (InvalidDataException) when (prior == null) { progress?.Invoke(key, "Sync blocked"); complete = false; continue; }
            // Invalidate the old receipt so an unchanged offer can repair a lost local file.
            if (chat.Blobs?.Any(file => file.Path.Length == 0) == true) inventory?.Receipts.Remove(key);
            var root = Convert.FromHexString(chat.Root);
            var scope = identity.Record(Scope(root));
            var scopeId = Hash(Pack(scope));
            var edit = identity.Record(3, root, scopeId, Array.Empty<object>(), 3, Encode(Hash(payload), payload.Length));
            var editId = Hash(Pack(edit));
            if (prior == null)
            {
                await Send(5, 1, root, new object[] { scopeId });
                await Send(5, 3, root, new object[] { editId });
            }
            else Check(prior[..128] == Hex(scopeId) + Hex(editId));
            var response = requestedHeaders ?? await Next();
            bool requested = response.Length == 2 && Number(response[0]) == 6;
            if (requested)
            {
                Expect(response, Want(scopeId, editId));
                Check(allowed(chat.Root));
                progress?.Invoke(key, "Syncing");
                await Send(7, scope);
                await Send(7, edit);
                await SendTree(editId, payload, () => allowed(key));
                response = await ServeChanges(chat, journal, editId, () => allowed(key));
            }
            if (!Receipt(response, key, editId, requested) || !allowed(key))
            {
                complete = false;
                continue;
            }
            if (fence != null && chat.Full && chat.Blobs is not { Count: > 0 })
                proofs!.Acknowledged(key, fence, payload, scopeId, editId);
            journal.Confirm(checkpoint, editId);
            progress?.Invoke(key, "Synced");
        }
        await Send(End);
        return complete;
    }

    private bool Receipt(object?[] response, string key, byte[] editId, bool requested)
    {
        if (Number(response[0]) == 9)
        {
            var code = Number(response[1]);
            Check(code is 1 or 2 || code == 3 && requested);
            Expect(response, new object[] { 9, code, editId });
            progress?.Invoke(key, code == 3 ? "Missing attachment" : code == 2 ? "Peer not sharing" :
                requested ? "Peer rejected" : "Generation active");
            return false;
        }
        Expect(ArrayOf(response, 2)[0], 7);
        Expect(identity.Verified(ArrayOf(response[1], 2)), new object[] { 5, local, editId, 1 });
        return true;
    }

    private async Task<object?[]> Transfer(byte[] id)
    {
        var packet = ArrayOf(await Next(), 2);
        Expect(packet[0], 7);
        var record = ArrayOf(packet[1], 2);
        Expect(Hash(Pack(record)), id);
        return identity.Verified(record);
    }

    internal async Task<bool> ReceiveChats(Func<SyncChat, bool> apply, IDictionary<string, string> applied,
        Func<string, bool> stillShared)
    {
        bool complete = true;
        var seen = new HashSet<string>();
        while (true)
        {
            var header = ArrayOf(await Next(), 4);
            if (header[2] is null) { Expect(header, End); return complete; }
            var root = Bytes(header[2]);
            var key = Hex(root);
            PeerInventory.Accept(seen, key);
            var scopeId = Bytes(ArrayOf(header[3], 1)[0]);
            Expect(header, new object[] { 5, 1, root, new object[] { scopeId } });
            var offer = ArrayOf(await Next(), 4);
            var id = Bytes(ArrayOf(offer[3], 1)[0]);
            Expect(offer, new object[] { 5, 3, root, new object[] { id } });
            if (canReceiveFull?.Invoke(key) != true)
            {
                await Send(9, 2, id);
                progress?.Invoke(key, "Sync blocked");
                complete = false;
                continue;
            }
            // A remembered edit can predate a newly started Run. Defer before ACK or WANT.
            if (generationActive?.Invoke(key) == true)
            {
                await Send(9, 1, id);
                progress?.Invoke(key, "Generation active");
                complete = false;
                continue;
            }
            if (!applied.TryGetValue(key, out var previous) || previous != Hex(id) || !stillShared(key))
            {
                var proof = proofs?.Read(key);
                if (proof != null && proof[128..] == Hex(scopeId) + Hex(id) && stillShared(key))
                {
                    Check(canReceiveFull(key));
                    applied[key] = Hex(id);
                    await Send(7, identity.Record(5, remote, id, 1));
                    progress?.Invoke(key, "Received");
                    continue;
                }
                progress?.Invoke(key, "Syncing");
                await Send(Want(scopeId, id));
                Expect(await Transfer(scopeId), Scope(root));
                var edit = ArrayOf(await Transfer(id), 6);
                var body = Bytes(edit[5], -1);
                Expect(edit, new object[] { 3, root, scopeId, Array.Empty<object>(), 3, body });
                body = await ReceiveTree(id, body);
                bool accepted;
                string reason = "Sync blocked";
                try
                {
                    accepted = await ReceiveChanges(root, id, body, apply);
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
                {
                    if (ex is Agora.Storage.SqliteConversationStore.SyncUnavailableException failure)
                        reason = failure.Code switch
                        {
                            "busy" => "Generation active",
                            "media" => "Missing attachment",
                            "limit" => "History limit",
                            _ => "Unsupported history"
                        };
                    accepted = false;
                }
                if (!accepted)
                {
                    progress?.Invoke(key, reason);
                    await Send(9, reason == "Missing attachment" ? 3 : 1, id);
                    complete = false;
                    continue;
                }
                proofs?.Received(key, body, scopeId, id);
                applied[key] = Hex(id);
            }
            Check(canReceiveFull(key));
            await Send(7, identity.Record(5, remote, id, 1));
            progress?.Invoke(key, "Received");
        }
    }

    // This optional half-duplex phase follows all text and library receipts.
    internal async Task ExchangeAnswers(AnswerTransfers files)
    {
        var pair = identity.Pair;
        for (int i = 0; ; i++)
        {
            var query = await Next();
            if (Number(query[0]) == 32) { Expect(query, new object[] { 32 }); break; }
            Check(i < 8 && query.Length == 5 && Number(query[0]) == 30);
            var request = Hash(Pack(query));
            int kind = checked((int)Number(query[3]));
            _ = AnswerTransfers.Limit(kind);
            var result = files.Offer(pair, Hex(Bytes(query[1])), Hex(Bytes(query[2])), Hex(Bytes(query[4])), kind);
            if (result is not { } offer || !files.Allowed(pair, offer.Item1)) { await Send(31); continue; }
            var (owner, blob) = offer;
            byte[] digest = Convert.FromHexString(blob.Hash);
            var descriptor = identity.Record(31, request, digest, blob.Size);
            await Send(31, descriptor);
            var edit = Hash(Pack(descriptor));
            var next = await Next();
            bool Allowed() => !token.IsCancellationRequested && files.Allowed(pair, owner);
            if (Number(next[0]) == 11)
            {
                Expect(next, new object[] { 11, edit, digest });
                Check(Allowed());
                await ServeFile(blob, edit, Allowed);
                next = await Next();
            }
            Expect(next, new object[] { 32, edit });
        }
        foreach (var item in files.Page())
        {
            var owner = item.Owner;
            string? result = null;
            try
            {
                if (item.Retired || !files.Allowed(pair, owner)) continue;
                object[] request = [30, Convert.FromHexString(owner.Root), Convert.FromHexString(owner.Wire),
                    item.Kind, Convert.FromHexString(item.Slot)];
                await Send(request);
                var packet = await Next();
                Expect(packet[0], 31);
                if (packet.Length == 1) continue;
                var signed = ArrayOf(ArrayOf(packet, 2)[1], 2);
                var content = ArrayOf(identity.Verified(signed), 4);
                long length = Number(content[3]);
                Check(length > 0 && length <= AnswerTransfers.Limit(item.Kind));
                var digest = Bytes(content[2]);
                Expect(content, new object[] { 31, Hash(Pack(request)), digest, length });
                var edit = Hash(Pack(signed));
                bool Allowed() => !item.Retired && !token.IsCancellationRequested && files.Allowed(pair, owner);
                if (!Allowed()) { await Send(32, edit); continue; }
                result = files.Reuse(item, Hex(digest), length);
                if (result != null)
                {
                    await Send(32, edit);
                    continue;
                }
                var tree = new SyncChat(owner.Root, "", [], [], true, [new(Hex(digest), length, "")]);
                var file = (await FetchFiles(tree, edit, true, Allowed)).Blobs!.Single();
                await Send(32, edit);
                if (Allowed()) result = files.Accept(item, file);
                else File.Delete(file.Path);
            }
            finally { item.Done.TrySetResult(result); }
        }
        await Send(32);
    }

    // Phase precedes both history streams. Signed statements bind the pair, root and exact
    // bytes. ACKs only cover durable applies, never messages deferred by pause or active work.
    internal async Task<bool> SendLife(PeerLifeDelivery delivery, IReadOnlyDictionary<string, string> states,
        IEnumerable<string> reopen, Func<string, bool> allowed)
    {
        var requests = delivery.Reopen(reopen).Select(Convert.FromHexString).Cast<object>().ToArray();
        await Send(11, requests);
        var (page, complete) = delivery.Pending(states);
        var sent = new Dictionary<string, (string Root, string Digest)>();
        int total = 0;
        foreach (var key in page)
        {
            if (!allowed(key)) { complete = false; continue; }
            var data = Utf8.GetBytes(states[key]);
            if (data.Length is < 1 or > 1_000_000) { complete = false; continue; }
            if (total + data.Length > 4_000_000) { complete = false; break; }
            total += data.Length;
            var digest = Hash(data);
            var record = identity.Record(8, roster, Convert.FromHexString(key), digest);
            sent.Add(Hex(Hash(Pack(record))), (key, Hex(digest)));
            await Send(12, record, data);
        }
        await Send(12, null, null);
        var ack = ArrayOf(await Next(), 2);
        Expect(ack[0], 13);
        var fields = ArrayOf(identity.Verified(ArrayOf(ack[1], 2)), 4);
        Expect(fields[0], 9);
        Expect(fields[1], roster);
        Expect(fields[2], local);
        foreach (var id in ArrayOf(fields[3]))
        {
            Check(sent.Remove(Hex(Bytes(id)), out var item));
            delivery.Accept(item.Root, item.Digest);
        }
        return complete && sent.Count == 0;
    }

    internal async Task ReceiveLife(Action<string, string> apply, Action<string> reopen)
    {
        var request = ArrayOf(await Next(), 2);
        Expect(request[0], 11);
        var seen = new HashSet<string>();
        foreach (var id in ArrayOf(request[1]))
        {
            var root = Hex(Bytes(id));
            PeerInventory.Accept(seen, root);
            reopen(root);
        }
        seen.Clear();
        var accepted = new List<object>();
        int total = 0;
        while (true)
        {
            var packet = ArrayOf(await Next(), 3);
            Expect(packet[0], 12);
            if (packet[1] == null) { Check(packet[2] == null); break; }
            var record = ArrayOf(packet[1], 2);
            var fields = ArrayOf(identity.Verified(record), 4);
            var root = Bytes(fields[2]);
            var bytes = Bytes(packet[2], -1);
            Check(bytes.Length is > 0 and <= 1_000_000 && (total += bytes.Length) <= 4_000_000);
            Expect(fields, new object[] { 8, roster, root, Hash(bytes) });
            PeerInventory.Accept(seen, Hex(root));
            try { apply(Hex(root), Utf8.GetString(bytes)); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ArgumentException
                or System.Text.Json.JsonException) { continue; }
            accepted.Add(Hash(Pack(record)));
        }
        await Send(13, identity.Record(9, roster, remote, accepted.ToArray()));
    }

    internal const int Chunk = 262144;
    private static int Size(long total, long offset) => (int)Math.Min(Chunk, total - offset);

    // A small signed edit commits to the exact bytes of a larger tree. Keep packet limits
    // unchanged even when a single tool response is larger than a transport frame.
    private async Task SendTree(byte[] id, byte[] body, Func<bool> allowed)
    {
        for (int offset = 0; offset < body.Length; offset += Chunk)
        {
            Check(allowed());
            await Send(10, id, offset, body.AsSpan(offset, Size(body.Length, offset)).ToArray());
        }
    }

    private async Task<byte[]> ReceiveTree(byte[] id, byte[] descriptor)
    {
        var header = ArrayOf(Decode(descriptor), 2);
        long length = Number(header[1]);
        Check(length is > 0 and <= TreeLimit);
        var body = new byte[length];
        for (int offset = 0; offset < body.Length; offset += Chunk)
        {
            var part = ArrayOf(await Next(), 4);
            Expect(part[0], 10);
            Expect(part[1], id);
            Expect(part[2], offset);
            Bytes(part[3], Size(length, offset)).CopyTo(body, offset);
        }
        Expect(Hash(body), Bytes(header[0]));
        return body;
    }

    private async Task<object?[]> ServeChanges(SyncChat chat, RunJournal journal, byte[] edit, Func<bool> allowed)
    {
        var files = (chat.Blobs ?? []).Where(f => f.Path.Length > 0).ToDictionary(f => f.Hash);
        while (true)
        {
            var request = await Next();
            if (Number(request[0]) == 14)
            {
                Expect(ArrayOf(request, 3)[1], edit);
                var changes = ArrayOf(request[2]);
                Check(changes.Length is > 0 and <= PeerInventory.PageSize);
                foreach (var value in changes)
                {
                    var key = Bytes(value);
                    var data = journal.Take(Hex(key));
                    await SendTree(key, data, allowed);
                }
                continue;
            }
            if (Number(request[0]) != 11) return request;
            var digest = Bytes(ArrayOf(request, 3)[2]);
            Expect(request, new object[] { 11, edit, digest });
            Check(allowed());
            if (!files.Remove(Hex(digest), out var blob)) throw Bad();
            progress?.Invoke(chat.Root, "Transferring attachments");
            await ServeFile(blob, edit, allowed);
        }
    }

    private async Task ServeFile(SyncBlob blob, byte[] edit, Func<bool> allowed)
    {
        var digest = Convert.FromHexString(blob.Hash);
        using var file = new FileStream(blob.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(file.Length == blob.Size);
        var hashes = new List<byte[]>();
        var buffer = new byte[Chunk];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (file.Position < blob.Size)
        {
            int count = Size(blob.Size, file.Position);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token);
            hash.AppendData(buffer, 0, count);
            hashes.Add(SHA256.HashData(buffer.AsSpan(0, count)));
        }
        Expect(hash.GetHashAndReset(), digest);
        var manifest = identity.Record(4, edit, PeerIdentity.Random(), digest, blob.Size, hashes.ToArray());
        var manifestId = Hash(Pack(manifest));
        await Send(7, manifest);
        var resume = ArrayOf(await Next(), 3);
        var start = Number(resume[2]);
        Expect(resume, new object[] { 12, manifestId, start });
        Check(start <= hashes.Count);
        file.Position = Math.Min(start * Chunk, blob.Size);
        for (int i = (int)start; i < hashes.Count; i++)
        {
            Check(allowed());
            var bytes = new byte[Size(blob.Size, file.Position)];
            await file.ReadExactlyAsync(bytes, token);
            Expect(Hash(bytes), hashes[i]);
            await Send(13, manifestId, i, bytes);
        }
    }

    internal static int VerifyPrefix(Stream stream, long size, byte[][] hashes)
    {
        stream.Position = 0;
        int index = 0;
        var buffer = new byte[Chunk];
        while (index < hashes.Length)
        {
            int count = Size(size, stream.Position);
            if (stream.Length - stream.Position < count) break;
            stream.ReadExactly(buffer.AsSpan(0, count));
            if (!Same(SHA256.HashData(buffer.AsSpan(0, count)), hashes[index]))
            {
                stream.Position -= count;
                break;
            }
            index++;
        }
        stream.SetLength(stream.Position);
        return index;
    }

    internal static void PruneIncoming(string directory, IReadOnlySet<string>? keep = null)
    {
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
        if (keep == null)
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.ack"))
            {
                if (file.Name.Length < 64 || file.Name[64..] is not (".received.ack" or ".sent.ack") ||
                    !file.Name[..64].All(char.IsAsciiHexDigitLower) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try { file.Delete(); }
                catch (IOException) { /* An active exchange may still own this checkpoint. */ }
            }
            try { File.Delete(Path.Combine(directory, ChangeInbox.Name)); }
            catch (IOException) { /* An active worker still owns this inbox. */ }
        }
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.part"))
        {
            if (file.Name.Length != 69 || !file.Name[..64].All(char.IsAsciiHexDigitLower) ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint) || keep?.Contains(file.Name) == true) continue;
            try { file.Delete(); }
            catch (IOException) { /* An exchange may still be unwinding after a pause. */ }
        }
    }

    private async Task<bool> ReceiveChanges(byte[] root, byte[] edit, byte[] manifest, Func<SyncChat, bool> apply)
    {
        var local = cached?.Invoke(Hex(root));
        var checkpoint = new RunCheckpoint(staging, Hex(root), sent: false);
        var journal = RunJournal.Open(manifest, root, local, checkpoint, edit);
        if (journal.ConfirmedLocal) return true;
        using (var inbox = journal.Missing().Length > 1 ? new ChangeInbox(staging ?? throw Bad(), root, journal) : null)
        {
            foreach (var page in journal.Pages())
            {
                await Send(14, edit, page.Select(n => Convert.FromHexString(n.Hash)).ToArray());
                foreach (var need in page)
                {
                    var key = Convert.FromHexString(need.Hash);
                    var data = await ReceiveTree(key, Encode(key, need.Length));
                    journal.Receive(need, data);
                    inbox?.Append(data);
                }
                inbox?.Checkpoint();
            }
            inbox?.Complete();
        }
        var history = journal.Materialize();
        if (!apply(history)) return false;
        var have = (local?.Blobs ?? []).Where(b => b.Path.Length > 0).Select(b => b.Hash).ToHashSet();
        var missing = history.Blobs!.Where(b => !have.Contains(b.Hash) && journal.Available.Contains(b.Hash)).ToArray();
        if (missing.Length > 0)
        {
            // History is already durable. The peer can resume interrupted file transfers independently.
            var received = await FetchFiles(history with { Blobs = missing }, edit,
                allowed: () => canReceiveFull?.Invoke(history.Root) == true);
            try
            {
                var ready = received.Blobs!.ToDictionary(b => b.Hash);
                if (!apply(history with { Blobs = history.Blobs!.Select(b => ready.GetValueOrDefault(b.Hash, b)).ToArray() }))
                    return false;
            }
            finally { foreach (var file in received.Blobs!) File.Delete(file.Path); }
        }
        if (history.Blobs!.Any(b => !journal.Available.Contains(b.Hash)))
            throw new Agora.Storage.SqliteConversationStore.SyncUnavailableException("Pending sync file.", "media");
        journal.Confirm(checkpoint, edit);
        return true;
    }

    private async Task<SyncChat> FetchFiles(SyncChat chat, byte[] edit, bool answers = false, Func<bool>? allowed = null)
    {
        if (chat.Blobs is not { Count: > 0 }) return chat;
        if (!answers) progress?.Invoke(chat.Root, "Transferring attachments");
        var directory = staging ?? throw Bad();
        if (answers) directory = Path.Combine(directory, "answers");
        Directory.CreateDirectory(directory);
        Check(!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint));
        PruneIncoming(directory, chat.Blobs.Select(b => b.Hash + ".part").ToHashSet());
        var result = new List<SyncBlob>();
        foreach (var blob in chat.Blobs)
        {
            token.ThrowIfCancellationRequested();
            if (allowed?.Invoke() == false) throw new OperationCanceledException("Sync grant retired.");
            string path = Path.Combine(directory, blob.Hash + ".part");
            if (File.Exists(path)) Check(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var digest = Convert.FromHexString(blob.Hash);
            file.Position = 0;
            if (file.Length != blob.Size || !Same(await SHA256.HashDataAsync(file, token), digest))
            {
                await Send(11, edit, digest);
                var packet = ArrayOf(await Next(), 2);
                Expect(packet[0], 7);
                var signed = ArrayOf(packet[1], 2);
                var manifest = ArrayOf(identity.Verified(signed), 6);
                var hashes = ArrayOf(manifest[5], (int)((blob.Size + Chunk - 1) / Chunk))
                    .Select(h => Bytes(h)).ToArray();
                Expect(manifest, new object[] { 4, edit, Bytes(manifest[2]), digest, blob.Size, hashes });
                byte[] id = Hash(Pack(signed));
                int index = VerifyPrefix(file, blob.Size, hashes);
                await Send(12, id, index);
                for (; index < hashes.Length; index++)
                {
                    var part = ArrayOf(await Next(), 4);
                    Expect(part[0], 13);
                    Expect(part[1], id);
                    Expect(part[2], index);
                    var bytes = Bytes(part[3], Size(blob.Size, file.Position));
                    Expect(Hash(bytes), hashes[index]);
                    if (allowed?.Invoke() == false) throw new OperationCanceledException("Sync grant retired.");
                    await file.WriteAsync(bytes, token);
                }
                file.Position = 0;
                Check(file.Length == blob.Size && Same(await SHA256.HashDataAsync(file, token), digest));
            }
            result.Add(blob with { Path = path });
        }
        return chat with { Blobs = result };
    }
}
