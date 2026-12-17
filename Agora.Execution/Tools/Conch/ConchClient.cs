using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConchClient
{
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly string apiKey;
    public ConchClient(HttpClient http, Uri endpoint, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0) throw new ArgumentException("Conch requires an origin URL.");
        this.http = http; this.endpoint = endpoint; this.apiKey = apiKey;
    }

    // Every operation has fresh keys and one attempt. Unknown mutation outcomes never authorize replay.
    public async Task<JsonObjectPayload> PostAsync(string path, JsonObjectPayload payload, CancellationToken token = default)
    {
        if (!new[] { "/jobs/start", "/jobs/list", "/jobs/get", "/jobs/stop", "/jobs/ack", "/file/read", "/file/write", "/file/edit", "/file/glob", "/file/grep" }
            .Contains(path, StringComparer.Ordinal)) throw new ArgumentException("Unknown Conch path.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(130));
        token = cancellation.Token;
        var peer = await HandshakeAsync(token).ConfigureAwait(false);
        using var pair = new WindowsX25519();
        var key = ConchCrypto.SessionKey(pair.Derive(peer));
        try
        {
            var ciphertext = ConchCrypto.Encrypt(key, Encoding.UTF8.GetBytes(payload.Json));
            using var request = Prepare(path, ciphertext, pair.PublicKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false),
                response.IsSuccessStatusCode ? 40 * 1024 * 1024 : 64 * 1024, token).ConfigureAwait(false);
            var body = new UTF8Encoding(false, true).GetString(bytes);
            if (!response.Headers.TryGetValues("X-Conch-Response-Signature", out var signatures) ||
                !ConchCrypto.Verify(ConchCrypto.ResponseSignature(key, (int)response.StatusCode, body), signatures.Single()))
                throw new CryptographicException("Conch response authentication failed; execution outcome is unknown.");
            if (!response.IsSuccessStatusCode) throw new IOException("Authenticated Conch HTTP status " + (int)response.StatusCode);
            return new JsonObjectPayload(new UTF8Encoding(false, true).GetString(ConchCrypto.Decrypt(key, body)));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task<byte[]> HandshakeAsync(CancellationToken token)
    {
        var challenge = ConchCrypto.Nonce();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "/public-key?challenge=" + challenge));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), 64 * 1024, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException("Conch handshake HTTP status " + (int)response.StatusCode);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        string Text(string name) => root.GetProperty(name).GetString() ?? throw new InvalidDataException("Missing Conch handshake field.");
        var publicKey = Text("public_key"); var nonce = Text("nonce"); var features = Text("features");
        if (Text("challenge") != challenge || string.IsNullOrEmpty(nonce) ||
            !ConchCrypto.Verify(ConchCrypto.Mac(apiKey, nonce + "|" + publicKey), Text("signature")) ||
            !ConchCrypto.Verify(ConchCrypto.Mac(apiKey, nonce + "|conch-handshake-v2|" + publicKey + "|" + challenge + "|" + features), Text("features_signature")) ||
            !new[] { "hkdf-extract-v2", "response-auth-v1", "sse-sequence-v1", "rejection-auth-v1" }.All(features.Split(',').Contains))
            throw new CryptographicException("Conch handshake authentication failed.");
        var decoded = ConchCrypto.Decode(publicKey);
        if (decoded.Length != 32) throw new CryptographicException("Invalid Conch server key.");
        return decoded;
    }

    private HttpRequestMessage Prepare(string path, string body, byte[] publicKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, path))
        { Content = new StringContent(body, Encoding.UTF8, "application/octet-stream") };
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string nonce = ConchCrypto.Nonce(), encoded = ConchCrypto.Encode(publicKey);
        request.Headers.Add("X-Encryption", "v2"); request.Headers.Add("X-Client-Public-Key", encoded);
        request.Headers.Add("X-Nonce", nonce); request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Signature", ConchCrypto.Mac(apiKey, timestamp + "|POST|" + path + "|" + ConchCrypto.Hash(Encoding.UTF8.GetBytes(body)) + "|" + nonce + "|" + encoded));
        return request;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var result = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return result.ToArray();
            if (count > limit - result.Length) throw new InvalidDataException("Conch wire response exceeds the byte limit.");
            result.Write(buffer, 0, count);
        }
    }
}
