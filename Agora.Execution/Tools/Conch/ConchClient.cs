using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed class ConchClient
{
    internal string TrustKey { get; } = Guid.NewGuid().ToString("N");
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly string apiKey;
    internal string KeyForEdit => apiKey;
    internal bool CanDelegate => !endpoint.Host.EndsWith(".tailcat.invalid", StringComparison.Ordinal);
    internal static ConchClient For(HttpClient http, ConchServerConfiguration server, string key)
    {
        if (server.Tunnel is { } address && Tailcat.Origin(address) == server.Endpoint)
            return new ConchClient(Tailcat.Client(address), server.Endpoint, key);
        if (server.Endpoint.Host.EndsWith(".tailcat.invalid", StringComparison.Ordinal)) throw new InvalidDataException();
        return new ConchClient(http, server.Endpoint, key);
    }

    public ConchClient(HttpClient http, Uri endpoint, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0) throw new ArgumentException("Conch requires an origin URL.");
        this.http = http; this.endpoint = endpoint; this.apiKey = apiKey;
    }

    // Rebuild the envelope for each read retry. For mutations only a proven pre-connect
    // failure permits a retry. A lost response must never duplicate a submitted write.
    public async Task<JsonObjectPayload> PostAsync(string path, JsonObjectPayload payload, CancellationToken token = default)
    {
        if (!new[] { "/jobs/start", "/jobs/list", "/jobs/get", "/jobs/stop", "/jobs/ack", "/file/read", "/file/write", "/file/edit", "/file/glob", "/file/grep",
            "/file/image", "/file/transfer/capabilities", "/file/transfer/info", "/file/transfer/read", "/file/transfer/probe",
            "/file/transfer/begin", "/file/transfer/chunk", "/file/transfer/pull", "/file/transfer/status", "/file/transfer/commit", "/file/transfer/abort" }
            .Contains(path, StringComparer.Ordinal)) throw new ArgumentException("Unknown Conch path.");
        bool read = path is "/file/read" or "/file/image" or "/file/glob" or "/file/grep" or "/jobs/list" or "/jobs/get"
            or "/file/transfer/capabilities" or "/file/transfer/info" or "/file/transfer/read" or "/file/transfer/status";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(130));
        token = cancellation.Token;
        for (int attempt = 0; ; attempt++)
        {
            var peer = await HandshakeAsync(token).ConfigureAwait(false);
            try { return await PostOnceAsync(path, payload, peer, token).ConfigureAwait(false); }
            catch (Exception e) when (attempt < 3 && !token.IsCancellationRequested &&
                (read ? ToolHttpRetry.Transient(e) : BeforeConnect(e)))
            {
                await ToolHttpRetry.DelayAsync(e, token).ConfigureAwait(false);
            }
        }
    }

    private static bool BeforeConnect(Exception failure) =>
        failure is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError, InnerException:
                System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused or
                    System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable } };

    private async Task<JsonObjectPayload> PostOnceAsync(string path, JsonObjectPayload payload, byte[] peer, CancellationToken token)
    {
        using var pair = ExecutionPlatform.Current.NewKeyPair();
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
            if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
            return new JsonObjectPayload(new UTF8Encoding(false, true).GetString(ConchCrypto.Decrypt(key, body)));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task<byte[]> HandshakeAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await HandshakeOnceAsync(token).ConfigureAwait(false); }
            catch (Exception e) when (attempt < 3 && !token.IsCancellationRequested && ToolHttpRetry.Transient(e))
            {
                await ToolHttpRetry.DelayAsync(e, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<byte[]> HandshakeOnceAsync(CancellationToken token)
    {
        var challenge = ConchCrypto.Nonce();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "/public-key?challenge=" + challenge));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), 64 * 1024, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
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

    // This legacy foreground endpoint is separate from durable /jobs execution; never replay it.
    public async Task<ConchExecutionResult> ExecuteAsync(JsonObjectPayload payload, Func<string, Task>? onOutput = null,
        CancellationToken token = default)
    {
        var root = payload.Element;
        string command = root.GetProperty("command").GetString() ?? throw new ArgumentException("Command is required.");
        int timeout = root.GetProperty("timeout_ms").GetInt32();
        string workdir = root.TryGetProperty("workdir", out var directory) ? directory.GetString() ?? "" : "";
        if (timeout is < 1 or > 295000 || string.IsNullOrWhiteSpace(command) ||
            Encoding.UTF8.GetByteCount(command) > 65536 || Encoding.UTF8.GetByteCount(workdir) > 32768)
            throw new ArgumentException("Conch execution request exceeds its limits.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(timeout + 30000));
        token = cancellation.Token;
        var peer = await HandshakeAsync(token).ConfigureAwait(false);
        using var pair = ExecutionPlatform.Current.NewKeyPair();
        var key = ConchCrypto.SessionKey(pair.Derive(peer));
        try
        {
            string encrypted = ConchCrypto.Encrypt(key, Encoding.UTF8.GetBytes(payload.Json));
            using var request = Prepare("/execute", encrypted, pair.PublicKey);
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var bytes = await ReadBoundedAsync(stream, 65536, token).ConfigureAwait(false);
                string body = new UTF8Encoding(false, true).GetString(bytes);
                if (!response.Headers.TryGetValues("X-Conch-Response-Signature", out var signatures) ||
                    !ConchCrypto.Verify(ConchCrypto.ResponseSignature(key, (int)response.StatusCode, body), signatures.Single()))
                    throw new CryptographicException("Conch response authentication failed; execution outcome is unknown.");
                throw new IOException("Authenticated Conch HTTP status " + (int)response.StatusCode);
            }
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Conch execution response is not an SSE stream; execution outcome is unknown.");
            return await ConchSseParser.ParseAsync(stream, ciphertext => new UTF8Encoding(false, true).GetString(ConchCrypto.Decrypt(key, ciphertext)),
                onOutput, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal async Task<JsonObject> TransferAsync(string action, object args, CancellationToken token)
    {
        var result = await PostAsync("/file/transfer/" + action, new(JsonSerializer.Serialize(args)), token).ConfigureAwait(false);
        var body = JsonNode.Parse(result.Json)!.AsObject();
        if (body["error"] is { } error) throw new IOException("Conch file transfer failed: " + error);
        return body;
    }

    // A destination receives a single pre-authorized read, never the source's API key.
    internal async Task<object> SealReadAsync(bool probe, object args, CancellationToken token)
    {
        if (!CanDelegate) throw new InvalidOperationException("Tailcat requires client-mediated transfer.");
        var path = "/file/transfer/" + (probe ? "capabilities" : "read");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var peer = await HandshakeAsync(timeout.Token).ConfigureAwait(false);
        using var pair = ExecutionPlatform.Current.NewKeyPair();
        byte[] key = ConchCrypto.SessionKey(pair.Derive(peer));
        try
        {
            string body = ConchCrypto.Encrypt(key, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args)));
            using var request = Prepare(path, body, pair.PublicKey);
            string Header(string field) => request.Headers.GetValues("X-" + field).Single();
            return new { origin = endpoint.GetLeftPart(UriPartial.Authority), body, session = Convert.ToBase64String(key),
                signature = Header("Signature"), timestamp = Header("Timestamp"), nonce = Header("Nonce"),
                client_key = Header("Client-Public-Key") };
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
