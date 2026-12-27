using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class ConchClient
{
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
