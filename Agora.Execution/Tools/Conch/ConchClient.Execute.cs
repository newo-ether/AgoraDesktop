using System.Security.Cryptography;
using System.Text;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConchClient
{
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
}
