using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal sealed class PeerUpgradeRequired() : Exception("Update both devices to sync");

internal sealed partial class PeerProtocol(PeerIdentity identity, Stream stream, CancellationToken token,
    string? staging = null, Action<string, string>? progress = null,
    Func<string, SyncChat?>? cached = null, Func<string, bool>? canReceiveFull = null, PeerInventory? inventory = null,
    Func<string, bool>? generationActive = null)
{
    private readonly byte[] local = identity.Id;
    private readonly byte[] remote = identity.RemoteId!;
    private readonly byte[] roster = identity.RosterId;
    private readonly byte[] owner = identity.Profile.Owner;

    internal static async Task<SslStream> Authenticate(Stream connection, PeerIdentity identity, bool pairing,
        CancellationToken ct, bool answers = false)
    {
        var alpn = new SslApplicationProtocol(pairing ? "agora-pair/1" : "agora-peer/1");
        List<SslApplicationProtocol> protocols = !pairing && answers ? [new("agora-peer/1+media"), alpn] : [alpn];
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
            var chat = read(key);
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
            catch (InvalidDataException) { progress?.Invoke(key, "Sync blocked"); complete = false; continue; }
            // Invalidate the old receipt so an unchanged offer can repair a lost local file.
            if (chat.Blobs?.Any(file => file.Path.Length == 0) == true) inventory?.Receipts.Remove(key);
            var root = Convert.FromHexString(chat.Root);
            var scope = identity.Record(Scope(root));
            var scopeId = Hash(Pack(scope));
            var edit = identity.Record(3, root, scopeId, Array.Empty<object>(), 3, Encode(Hash(payload), payload.Length));
            var editId = Hash(Pack(edit));
            await Send(5, 1, root, new object[] { scopeId });
            await Send(5, 3, root, new object[] { editId });
            var response = await Next();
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
            if (Number(response[0]) == 9)
            {
                var code = Number(response[1]);
                Check(code is 1 or 2 || code == 3 && requested);
                Expect(response, new object[] { 9, code, editId });
                progress?.Invoke(key, code == 3 ? "Missing attachment" : code == 2 ? "Peer not sharing" :
                    requested ? "Peer rejected" : "Generation active");
                complete = false;
                continue;
            }
            Expect(ArrayOf(response, 2)[0], 7);
            Expect(identity.Verified(ArrayOf(response[1], 2)), new object[] { 5, local, editId, 1 });
            journal.Confirm(checkpoint, editId);
            progress?.Invoke(key, "Synced");
        }
        await Send(End);
        return complete;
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
            if (!applied.TryGetValue(key, out var previous) || previous != Hex(id) || !stillShared(key))
            {
                // Defer before WANT to avoid fetching a tree and files that cannot yet be applied.
                if (generationActive?.Invoke(key) == true)
                {
                    await Send(9, 1, id);
                    progress?.Invoke(key, "Generation active");
                    complete = false;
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
                applied[key] = Hex(id);
            }
            await Send(7, identity.Record(5, remote, id, 1));
            progress?.Invoke(key, "Received");
        }
    }
}
