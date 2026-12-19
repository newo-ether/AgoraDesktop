using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Agora.Execution;

// Deliberately separate from portable preferences and chat storage. A restored archive
// cannot supply an identity, authorize a browser or start a listener.
internal sealed class WebUiIdentity
{
    internal sealed record Preferences(int Port = 8686, bool Https = true, string? Salt = null, string? Hash = null,
        string[]? Sessions = null, long LockedUntil = 0, int Failures = 0, bool Enabled = false);
    private readonly object gate = new();
    private readonly SemaphoreSlim loginGate = new(1, 1);
    private readonly string file;
    private readonly string certificatePath;
    private readonly IProviderKeyVault? vault;
    private readonly string vaultKey;
    private readonly TimeProvider clock;
    private Preferences settings;
    private const int Rounds = 600_000;
    private const int SessionLimit = 64;
    internal Preferences Settings { get { lock (gate) return settings; } }
    internal event Action? Revoked;

    internal WebUiIdentity(string root, IProviderKeyVault? vault, TimeProvider clock)
    {
        this.vault = vault;
        this.clock = clock;
        string directory = Path.Combine(root, "webui");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        file = Path.Combine(directory, "local.json");
        certificatePath = Path.Combine(directory, "identity.pfx");
        vaultKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))));
        settings = new();
        if (!File.Exists(file)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(file));
            if (loaded is not { Port: >= 1024 and <= 65535 }) return;
            if (loaded.Hash is not null && (loaded.Salt is null || Convert.FromBase64String(loaded.Hash).Length != 32 ||
                Convert.FromBase64String(loaded.Salt).Length != 16)) return;
            settings = loaded;
        }
        catch (Exception e) when (e is JsonException or FormatException) { }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private void Save(Preferences next)
    {
        AtomicWrite(file, JsonSerializer.SerializeToUtf8Bytes(next));
        settings = next;
    }

    internal void SetEndpoint(int port, bool https)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        lock (gate) Save(settings with { Port = port, Https = https });
    }

    internal void SetEnabled(bool enabled)
    {
        lock (gate) Save(settings with { Enabled = enabled });
    }

    internal async Task SetPasswordAsync(string password)
    {
        if (password.Length is < 8 or > 512) throw new ArgumentException("Use between 8 and 512 characters.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = await Task.Run(() => Hash(password, salt)).ConfigureAwait(false);
        lock (gate) Save(settings with { Salt = Convert.ToBase64String(salt), Hash = Convert.ToBase64String(hash),
            Sessions = null, LockedUntil = 0, Failures = 0 });
        Revoked?.Invoke();
    }

    private static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Rounds, HashAlgorithmName.SHA256, 32);
    private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    internal bool Valid(string? token)
    {
        if (token is not { Length: 64 }) return false;
        lock (gate) return settings.Hash is not null && settings.Sessions?.Contains(Digest(token)) == true;
    }

    internal void Logout(string? token)
    {
        if (token is null) return;
        lock (gate)
        {
            if (!Valid(token)) return;
            string key = Digest(token);
            Save(settings with { Sessions = settings.Sessions!.Where(value => value != key).ToArray() });
        }
        Revoked?.Invoke();
    }

    internal sealed record Login(int Code, string? Token = null, int Attempts = 0, int RetryAfter = 0);

    internal async Task<Login> AuthenticateAsync(string password, CancellationToken token)
    {
        await loginGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var saved = Settings;
            if (saved.Hash is null || saved.Salt is null) return new(503);
            long until = saved.LockedUntil - clock.GetUtcNow().ToUnixTimeSeconds();
            if (until > 0) return new(429, RetryAfter: (int)Math.Min(300, until));
            var actual = Hash(password, Convert.FromBase64String(saved.Salt));
            bool matches = CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(saved.Hash));
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (settings.Hash != saved.Hash) return new(503);
                if (!matches)
                {
                    int failures = saved.Failures + 1;
                    if (failures < 10)
                    {
                        Save(settings with { Failures = failures });
                        return new(401, Attempts: 10 - failures);
                    }
                    Save(settings with { Failures = 0, LockedUntil = clock.GetUtcNow().ToUnixTimeSeconds() + 300 });
                    return new(429, RetryAfter: 300);
                }
                string session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var sessions = (settings.Sessions ?? []).Append(Digest(session)).TakeLast(SessionLimit).ToArray();
                Save(settings with { Failures = 0, LockedUntil = 0, Sessions = sessions });
                Revoked?.Invoke();
                return new(200, session);
            }
        }
        finally { loginGate.Release(); }
    }

    // Desktop installations keep the PKCS#12 wrapping secret in a dedicated OS credential namespace.
    private static X509KeyStorageFlags KeyFlags => OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;

    internal X509Certificate2 Certificate(IReadOnlyList<IPAddress> addresses, bool regenerate)
    {
        // The machine name resolves on the tailnet and LAN, so the certificate must name it too.
        string host = Environment.MachineName.ToLowerInvariant();
        var secret = vault?.Get(vaultKey);
        if (!regenerate && File.Exists(certificatePath))
        {
            var loaded = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, secret, KeyFlags);
            if (loaded.NotAfter.ToUniversalTime() > clock.GetUtcNow().UtcDateTime && loaded.HasPrivateKey &&
                (host.Length == 0 || loaded.MatchesHostname(host))) return loaded;
            loaded.Dispose();
        }
        if (secret is null && vault is not null)
        {
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            vault.Set(vaultKey, secret);
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Agora Desktop", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        if (host.Length > 0) san.AddDnsName(host);
        foreach (var ip in addresses) san.AddIpAddress(ip);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var certificate = request.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-5), clock.GetUtcNow().AddDays(365));
        var bytes = certificate.Export(X509ContentType.Pfx, secret);
        AtomicWrite(certificatePath, bytes);
        return X509CertificateLoader.LoadPkcs12(bytes, secret, KeyFlags);
    }
}
