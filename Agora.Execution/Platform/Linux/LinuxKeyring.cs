using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution;

// Use the desktop Secret Service (GNOME Keyring, KWallet, KeePassXC, ...).
// No secret appears in argv, a process environment, an error or a settings file.
internal sealed class LinuxKeyring(string prefix) : ISystemProviderKeyVault
{
    private static CryptographicException Unavailable() =>
        new("Unlock your desktop keyring and check that Secret Service and secret-tool are installed.");

    private string? Run(string command, string provider, string? value = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix + provider.ToUpperInvariant())));
        var info = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add(command);
        if (command == "store") info.ArgumentList.Add("--label=Agora Desktop");
        info.ArgumentList.Add("application");
        info.ArgumentList.Add("com.newoether.AgoraDesktop");
        info.ArgumentList.Add("item");
        info.ArgumentList.Add(id);
        try
        {
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var p = Process.Start(info) ?? throw Unavailable();
            using var cancel = timer.Token.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            Task<string> result = p.StandardOutput.ReadToEndAsync(timer.Token);
            Task<string> errors = p.StandardError.ReadToEndAsync(timer.Token);
            if (value != null) p.StandardInput.Write(value);
            p.StandardInput.Close();
            p.WaitForExitAsync(timer.Token).GetAwaiter().GetResult();
            string output = result.GetAwaiter().GetResult();
            string error = errors.GetAwaiter().GetResult();
            if (p.ExitCode == 1 && command != "store" && output.Length == 0 && error.Length == 0) return null;
            if (p.ExitCode != 0) throw Unavailable();
            return output;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
            or OperationCanceledException or UnauthorizedAccessException) { throw Unavailable(); }
    }

    public string? Get(string provider)
    {
        string? data = Run("lookup", provider);
        if (data == null) return null;
        if (!data.StartsWith("v1.", StringComparison.Ordinal)) throw Unavailable();
        try
        {
            var bytes = Convert.FromBase64String(data[3..]);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (FormatException) { throw Unavailable(); }
    }

    public void Set(string provider, string? key)
    {
        if (string.IsNullOrEmpty(key)) { Delete(provider); return; }
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        try { Run("store", provider, "v1." + Convert.ToBase64String(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Delete(string provider)
    {
        if (!string.IsNullOrWhiteSpace(provider)) Run("clear", provider);
    }
}

// The Secret Service retains a small key per purpose. Large OAuth records and
// the paired-device profile remain authenticated, independent, local records.
// Never generate a replacement key for an existing, unreadable record.
internal sealed class LinuxRecordProtection(IProviderKeyVault keys) : IRecordProtection
{
    private readonly object _gate = new();
    private static ReadOnlySpan<byte> Magic => "AGORA\x01"u8;
    private const int Nonce = 12, Tag = 16;
    private static int Header => Magic.Length + Nonce + Tag;

    private byte[] Key(string purpose, bool create)
    {
        lock (_gate)
        {
            var stored = keys.Get(purpose);
            if (stored == null && create)
            {
                var next = RandomNumberGenerator.GetBytes(32);
                try
                {
                    keys.Set(purpose, Convert.ToBase64String(next));
                    stored = keys.Get(purpose);
                }
                finally { CryptographicOperations.ZeroMemory(next); }
            }
            var key = new byte[32];
            if (stored == null || !Convert.TryFromBase64String(stored, key, out var length) || length != key.Length)
            {
                CryptographicOperations.ZeroMemory(key);
                throw new CryptographicException("Credential key unavailable.");
            }
            return key;
        }
    }

    public byte[] Protect(string purpose, byte[] plain, bool create)
    {
        byte[] key = Key(purpose, create);
        try
        {
            var output = new byte[checked(Header + plain.Length)];
            Magic.CopyTo(output);
            var nonce = output.AsSpan(Magic.Length, Nonce);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, Tag);
            cipher.Encrypt(nonce, plain, output.AsSpan(Header), output.AsSpan(Header - Tag, Tag), Encoding.UTF8.GetBytes(purpose));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public byte[] Unprotect(string purpose, byte[] stored)
    {
        if (stored.Length < Header || !stored.AsSpan().StartsWith(Magic))
            throw new CryptographicException("Unrecognized local record.");
        byte[] key = Key(purpose, false);
        try
        {
            var output = new byte[stored.Length - Header];
            using var cipher = new AesGcm(key, Tag);
            cipher.Decrypt(stored.AsSpan(Magic.Length, Nonce), stored.AsSpan(Header),
                stored.AsSpan(Header - Tag, Tag), output, Encoding.UTF8.GetBytes(purpose));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
