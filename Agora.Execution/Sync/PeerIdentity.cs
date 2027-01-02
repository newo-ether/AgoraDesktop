using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// A two-device installation. The protected profile never contains the recovery secret.
internal sealed record PeerProfile(string Address, byte[] Certificate, byte[] SigningSeed, byte[] ReceivingSeed,
    byte[] Owner, byte[] Genesis, byte[]? Roster = null, byte[]? PhoneKeys = null, bool Enabled = true, bool SyncNewChats = false,
    long DraftGeneration = 0, string? Tunnel = null)
{
    public string? Target { get; init; }
    public PreviousRoute? Rollback { get; init; }
    public override string ToString() => "PeerProfile";
}

internal sealed class PeerIdentity : IDisposable
{
    internal readonly PeerProfile Profile;
    internal readonly X509Certificate2 Certificate;
    internal readonly object?[] Keys;
    internal readonly byte[] Id;
    internal readonly byte[] RosterId;
    internal readonly object?[]? Remote;
    internal readonly byte[]? RemoteId;
    internal string Pair => Hex(RosterId);
    internal static byte[] Random(int n = 32) => RandomNumberGenerator.GetBytes(n);
    internal static byte[] Device(object?[] keys) => Hash(Domain("device", (object)keys));

    internal PeerIdentity(PeerProfile profile)
    {
        Profile = profile;
        Certificate = X509CertificateLoader.LoadPkcs12(profile.Certificate, "");
        Keys = [Public(profile.SigningSeed), ReceivePublic(profile.ReceivingSeed),
            Hash(Certificate.PublicKey.ExportSubjectPublicKeyInfo())];
        Id = Device(Keys);
        RosterId = Hash(profile.Roster ?? profile.Genesis);
        if (profile.PhoneKeys is { } remote)
        {
            Remote = ArrayOf(Decode(remote), 3);
            RemoteId = Device(Remote);
        }
    }

    internal static string Token(string prefix, byte[] bytes) => prefix +
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static (PeerProfile, string) Create(string host)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=Agora Sync", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-2), now.AddYears(3));
        var recovery = Random();
        var ownerSeed = HKDF.DeriveKey(HashAlgorithmName.SHA256, recovery, 32, new byte[32], "agora/1/owner"u8.ToArray());
        var backupSeed = HKDF.DeriveKey(HashAlgorithmName.SHA256, recovery, 32, new byte[32], "agora/1/backup"u8.ToArray());
        try
        {
            var owner = Public(ownerSeed);
            var sign = Random();
            var receive = Random();
            object?[] keys = [Public(sign), ReceivePublic(receive), Hash(cert.PublicKey.ExportSubjectPublicKeyInfo())];
            object?[] entry = [keys, Random(16), 0, 1];
            var genesis = Signed(ownerSeed, owner, owner, [1, 0, Array.Empty<object>(), new[] { entry },
                Array.Empty<object>(), ReceivePublic(backupSeed)]);
            var profile = new PeerProfile(host, cert.Export(X509ContentType.Pkcs12, ""), sign, receive, owner, Pack(genesis));
            return (profile, Token("agora-recovery-v1.", Encode(1, recovery, owner)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ownerSeed);
            CryptographicOperations.ZeroMemory(backupSeed);
            CryptographicOperations.ZeroMemory(recovery);
        }
    }

    private static byte[] Public(byte[] seed) => new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();
    private static byte[] ReceivePublic(byte[] seed) => new X25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();

    private static byte[] Sign(byte[] key, byte[] input)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(key, 0));
        signer.BlockUpdate(input, 0, input.Length);
        return signer.GenerateSignature();
    }

    internal byte[] Sign(byte[] input) => Sign(Profile.SigningSeed, input);

    internal static void Verify(byte[] publicKey, byte[] input, byte[] signature)
    {
        Check(Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.ValidatePublicKeyFull(publicKey, 0));
        var signer = new Ed25519Signer();
        signer.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
        signer.BlockUpdate(input, 0, input.Length);
        Check(signer.VerifySignature(signature));
    }

    private static object?[] Signed(byte[] seed, byte[] owner, byte[] signer, object?[] content)
    {
        byte[] t = Encode(1, owner, signer, content);
        return [t, Sign(seed, Domain("record", t))];
    }

    internal object?[] Record(params object?[] content) => Signed(Profile.SigningSeed, Profile.Owner, Id, content);
    internal object?[] Verified(object?[] record)
    {
        ArrayOf(record, 2);
        byte[] t = Bytes(record[0], -1);
        Check(t.Length <= 768 * 1024);
        Verify(Bytes(Remote![0]), Domain("record", t), Bytes(record[1], 64));
        var statement = ArrayOf(Decode(t), 4);
        Expect(statement[0], 1);
        Expect(statement[1], Profile.Owner);
        Expect(statement[2], RemoteId);
        return ArrayOf(statement[3]);
    }

    internal object?[] Invitation(long expiry, string? tunnel = null)
    {
        if (tunnel != null) return [2, Profile.Owner, Keys, Random(), expiry, new object?[][] { [tunnel, PeerTarget.Default] }];
        var target = PeerTarget.Parse(Profile.Target ?? Profile.Address);
        var v1 = target.Port == PeerTarget.Default && System.Net.IPAddress.TryParse(target.Host, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        return [v1 ? 1 : 3, Profile.Owner, Keys, Random(), expiry, new object?[][] { [target.Host, target.Port] }];
    }

    internal (PeerProfile Profile, string Comparison, object?[] Grant) Join(object?[] invite, object?[] join)
    {
        ArrayOf(join, 5);
        Expect(join[0], 3);
        Expect(join[1], invite[3]);
        var remote = ArrayOf(join[2], 3);
        for (int i = 0; i < 3; i++)
        {
            var part = Bytes(remote[i]);
            Check(part.Any(x => x != 0) && !Keys.Any(k => Same(Bytes(k), part)));
            for (int j = 0; j < i; j++) Check(!Same(part, Bytes(remote[j])));
        }
        var invitationHash = Hash(Pack(invite));
        Verify(Bytes(remote[0]), Domain("join", invitationHash, remote, Bytes(join[3])), Bytes(join[4], 64));
        var joinHash = Hash(Pack(join));
        var fingerprint = Hex(Hash(Domain("compare", invitationHash, joinHash))[..16]);
        var first = ArrayOf(Decode(Profile.Genesis), 2);
        var original = ArrayOf(Decode(Bytes(first[0], -1))[3]);
        object?[] member = [remote, joinHash[..16], 0, 0];
        var entries = new[] { ArrayOf(ArrayOf(original[3])[0]), member }
            .OrderBy(x => Hex(Device(ArrayOf(x[0]))), StringComparer.Ordinal).ToArray();
        var roster = Record(1, 1, new object[] { Hash(Profile.Genesis) }, entries, Array.Empty<object>(), original[5]);
        var enrolled = Profile with { Roster = Pack(roster), PhoneKeys = Pack(remote) };
        return (enrolled, string.Join(" ", fingerprint.Chunk(4).Select(x => new string(x))),
            [4, invite[3], joinHash, roster]);
    }

    public void Dispose() => Certificate.Dispose();
}
