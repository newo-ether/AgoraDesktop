using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution;

// Windows CNG owns X25519 arithmetic and private key lifetime.
public sealed class WindowsX25519 : IConchKeyPair
{
    private IntPtr algorithm;
    private IntPtr key;
    public byte[] PublicKey { get; }
    public WindowsX25519(byte[]? privateKey = null, byte[]? publicKey = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Conch X25519 requires Windows CNG.");
        try
        {
            Check(BCryptOpenAlgorithmProvider(out algorithm, "ECDH", null, 0));
            var curve = Encoding.Unicode.GetBytes("curve25519\0");
            Check(BCryptSetProperty(algorithm, "ECCCurveName", curve, curve.Length, 0));
            if (privateKey is null)
            {
                Check(BCryptGenerateKeyPair(algorithm, out key, 255, 0));
                Check(BCryptFinalizeKeyPair(key, 0));
            }
            else
            {
                if (privateKey.Length != 32 || publicKey?.Length != 32) throw new ArgumentException("X25519 key length must be 32 bytes.");
                var scalar = (byte[])privateKey.Clone();
                scalar[0] &= 248; scalar[31] = (byte)((scalar[31] & 127) | 64);
                var blob = Blob(publicKey, scalar);
                CryptographicOperations.ZeroMemory(scalar);
                try { Check(BCryptImportKeyPair(algorithm, IntPtr.Zero, "ECCPRIVATEBLOB", out key, blob, blob.Length, 0)); }
                finally { CryptographicOperations.ZeroMemory(blob); }
            }
            Check(BCryptExportKey(key, IntPtr.Zero, "ECCPUBLICBLOB", null, 0, out var size, 0));
            var exported = new byte[size];
            Check(BCryptExportKey(key, IntPtr.Zero, "ECCPUBLICBLOB", exported, exported.Length, out _, 0));
            if (size != 72 || BitConverter.ToInt32(exported, 4) != 32) throw new CryptographicException("Unexpected CNG X25519 key blob.");
            PublicKey = exported[8..40];
        }
        catch { Dispose(); throw; }
    }
    public byte[] Derive(byte[] publicKey)
    {
        if (key == IntPtr.Zero) throw new ObjectDisposedException(nameof(WindowsX25519));
        if (publicKey.Length != 32) throw new ArgumentException("X25519 peer key length must be 32 bytes.");
        IntPtr peer = IntPtr.Zero, secret = IntPtr.Zero;
        try
        {
            var blob = Blob(publicKey, null);
            Check(BCryptImportKeyPair(algorithm, IntPtr.Zero, "ECCPUBLICBLOB", out peer, blob, blob.Length, 0));
            Check(BCryptSecretAgreement(key, peer, out secret, 0));
            var result = new byte[32];
            Check(BCryptDeriveKey(secret, "TRUNCATE", IntPtr.Zero, result, result.Length, out var size, 0));
            if (size != 32 || result.All(value => value == 0)) throw new CryptographicException("Invalid X25519 shared secret.");
            // CNG's raw-secret KDF returns big-endian; RFC 7748 encodes the field element little-endian.
            Array.Reverse(result);
            return result;
        }
        finally { if (secret != IntPtr.Zero) BCryptDestroySecret(secret); if (peer != IntPtr.Zero) BCryptDestroyKey(peer); }
    }
    private static byte[] Blob(byte[] publicKey, byte[]? privateKey)
    {
        var blob = new byte[privateKey is null ? 72 : 104];
        BitConverter.GetBytes(privateKey is null ? 0x504B4345 : 0x564B4345).CopyTo(blob, 0);
        BitConverter.GetBytes(32).CopyTo(blob, 4);
        publicKey.CopyTo(blob, 8);
        if (privateKey is not null) privateKey.CopyTo(blob, 72);
        return blob;
    }
    private static void Check(int status) { if (status != 0) throw new CryptographicException("CNG X25519 failed: " + status.ToString("X8")); }
    public void Dispose()
    {
        if (key != IntPtr.Zero) { BCryptDestroyKey(key); key = IntPtr.Zero; }
        if (algorithm != IntPtr.Zero) { BCryptCloseAlgorithmProvider(algorithm, 0); algorithm = IntPtr.Zero; }
    }
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string id, string? implementation, int flags);
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptSetProperty(IntPtr handle, string name, byte[] input, int length, int flags);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptGenerateKeyPair(IntPtr algorithm, out IntPtr key, int length, int flags);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptFinalizeKeyPair(IntPtr key, int flags);
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptImportKeyPair(IntPtr algorithm, IntPtr import, string type, out IntPtr key, byte[] blob, int length, int flags);
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptExportKey(IntPtr key, IntPtr export, string type, byte[]? blob, int length, out int result, int flags);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptSecretAgreement(IntPtr privateKey, IntPtr publicKey, out IntPtr secret, int flags);
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptDeriveKey(IntPtr secret, string kdf, IntPtr parameters, byte[] result, int length, out int size, int flags);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptDestroySecret(IntPtr secret);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptDestroyKey(IntPtr key);
    [DllImport("bcrypt.dll")]
    private static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, int flags);
}
