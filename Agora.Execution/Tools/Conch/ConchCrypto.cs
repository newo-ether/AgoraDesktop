using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution;

public static class ConchCrypto
{
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] Decode(string text)
    {
        if (text.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '=')))
            throw new CryptographicException("Invalid Conch base64url.");
        return Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '='));
    }
    public static string Nonce() => Encode(RandomNumberGenerator.GetBytes(12));
    public static byte[] SessionKey(byte[] sharedSecret)
    {
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, new byte[32], Encoding.UTF8.GetBytes("conch-agora-v2")); }
        finally { CryptographicOperations.ZeroMemory(sharedSecret); }
    }
    public static string Encrypt(byte[] key, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var result = new byte[12 + plaintext.Length + 16]; nonce.CopyTo(result, 0);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, result.AsSpan(12, plaintext.Length), result.AsSpan(12 + plaintext.Length, 16));
        return Encode(result);
    }
    public static byte[] Decrypt(byte[] key, string ciphertext)
    {
        var raw = Decode(ciphertext);
        if (raw.Length < 28) throw new CryptographicException("Conch ciphertext is too short.");
        var result = new byte[raw.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(12, result.Length), raw.AsSpan(12 + result.Length, 16), result);
        return result;
    }
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Mac(string apiKey, string payload) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiKey), Encoding.UTF8.GetBytes(payload)));
    public static bool Verify(string expected, string received) => received.Length == 64 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(received));
    public static string ResponseSignature(byte[] key, int status, string body)
    {
        var authentication = new byte[32];
        HKDF.Expand(HashAlgorithmName.SHA256, key, authentication, Encoding.UTF8.GetBytes("conch-response-auth-v1"));
        try { return Convert.ToHexStringLower(HMACSHA256.HashData(authentication,
            Encoding.UTF8.GetBytes("conch-response-v1|" + status + "|" + Hash(Encoding.UTF8.GetBytes(body))))); }
        finally { CryptographicOperations.ZeroMemory(authentication); }
    }
}
