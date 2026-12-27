using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Execution;

namespace Agora.Runtime.Tests;

internal sealed class ConchFixture : HttpMessageHandler
{
    public const string Credential = "synthetic-conch-session";
    private readonly HttpMessageInvoker provider = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    private readonly IConchKeyPair key = ExecutionPlatform.Current.NewKeyPair();
    public Func<string, JsonElement, object>? Respond { get; init; }
    public List<string> Paths { get; } = [];
    public string State { get; set; } = "succeeded";
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Polled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.IsLoopback && request.RequestUri.AbsolutePath.StartsWith("/custom/", StringComparison.Ordinal))
            return await provider.SendAsync(request, cancellationToken);
        if (request.Method == HttpMethod.Get)
        {
            var challenge = request.RequestUri!.Query["?challenge=".Length..];
            string nonce = ConchCrypto.Nonce(), pub = ConchCrypto.Encode(key.PublicKey);
            const string features = "hkdf-extract-v2,response-auth-v1,sse-sequence-v1,rejection-auth-v1";
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { public_key = pub, nonce, challenge, features,
                signature = ConchCrypto.Mac(Credential, nonce + "|" + pub), features_signature = ConchCrypto.Mac(Credential,
                    nonce + "|conch-handshake-v2|" + pub + "|" + challenge + "|" + features) })) };
        }
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var client = request.Headers.GetValues("X-Client-Public-Key").Single();
        var session = ConchCrypto.SessionKey(key.Derive(ConchCrypto.Decode(client)));
        try
        {
            using var document = JsonDocument.Parse(ConchCrypto.Decrypt(session, body));
            string path = request.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            object result;
            if (Respond is not null) result = Respond(path, document.RootElement);
            else if (path == "/jobs/start") { Started.TrySetResult(); result = new { job_id = "synthetic-job" }; }
            else if (path == "/jobs/stop") { State = "stopped"; Stopped.TrySetResult(); result = new { job_id = "synthetic-job", state = State }; }
            else if (path == "/jobs/get") { Polled.TrySetResult(); result = new { job_id = "synthetic-job", state = State, output = "remote synthetic output", exit_code = 0 }; }
            else result = new { content = "synthetic file", returned_bytes = 14, truncated = false };
            string encrypted = ConchCrypto.Encrypt(session, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result)));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(encrypted) };
            response.Headers.Add("X-Conch-Response-Signature", ConchCrypto.ResponseSignature(session, 200, encrypted));
            return response;
        }
        finally { CryptographicOperations.ZeroMemory(session); }
    }
    protected override void Dispose(bool disposing) { if (disposing) { key.Dispose(); provider.Dispose(); } base.Dispose(disposing); }
}
