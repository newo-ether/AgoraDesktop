using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConchTransportTests
{
    [Theory]
    [InlineData("ok")]
    [InlineData("challenge")]
    [InlineData("signature")]
    [InlineData("ciphertext")]
    [InlineData("unsigned")]
    [InlineData("oversized")]
    public async Task EncryptedExchangeAuthenticatesBothDirectionsAndNeverReplays(string scenario)
    {
        const string credential = "synthetic-conch-key";
        using var serverKey = ExecutionPlatform.Current.NewKeyPair();
        int posts = 0, handshakes = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                handshakes++;
                if (scenario == "oversized") return new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 65537)) };
                string challenge = request.RequestUri!.Query["?challenge=".Length..];
                string nonce = ConchCrypto.Nonce(), pub = ConchCrypto.Encode(serverKey.PublicKey);
                string features = "hkdf-extract-v2,response-auth-v1,sse-sequence-v1,rejection-auth-v1";
                return Json(new { public_key = pub, nonce, challenge = scenario == "challenge" ? "wrong" : challenge, features,
                    signature = ConchCrypto.Mac(credential, nonce + "|" + pub),
                    features_signature = ConchCrypto.Mac(credential, nonce + "|conch-handshake-v2|" + pub + "|" + challenge + "|" + features) });
            }
            posts++;
            string body = await request.Content!.ReadAsStringAsync(token);
            string Header(string name) => request.Headers.GetValues(name).Single();
            string timestamp = Header("X-Timestamp"), client = Header("X-Client-Public-Key"), nonceValue = Header("X-Nonce");
            Assert.Equal(ConchCrypto.Mac(credential, timestamp + "|POST|/jobs/start|" + ConchCrypto.Hash(Encoding.UTF8.GetBytes(body)) + "|" + nonceValue + "|" + client), Header("X-Signature"));
            var key = ConchCrypto.SessionKey(serverKey.Derive(ConchCrypto.Decode(client)));
            try
            {
                using var plaintext = JsonDocument.Parse(ConchCrypto.Decrypt(key, body));
                Assert.Equal("synthetic command", plaintext.RootElement.GetProperty("command").GetString());
                string encrypted = ConchCrypto.Encrypt(key, Encoding.UTF8.GetBytes("{\"job_id\":\"synthetic-job\"}"));
                string signature = ConchCrypto.ResponseSignature(key, 200, encrypted);
                if (scenario == "ciphertext") encrypted = ConchCrypto.Encrypt(key, Encoding.UTF8.GetBytes("{\"job_id\":\"changed\"}"));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(encrypted) };
                if (scenario != "unsigned") response.Headers.Add("X-Conch-Response-Signature", scenario == "signature" ? new string('0', 64) : signature);
                return response;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }));
        var conch = new ConchClient(http, new Uri("http://127.0.0.1:1/"), credential);
        if (scenario == "ok")
        {
            var response = await conch.PostAsync("/jobs/start", new JsonObjectPayload("{\"command\":\"synthetic command\"}"), TestContext.Current.CancellationToken);
            Assert.Equal("synthetic-job", response.Element.GetProperty("job_id").GetString());
        }
        else if (scenario == "oversized") await Assert.ThrowsAsync<InvalidDataException>(() => conch.PostAsync("/jobs/start", new JsonObjectPayload("{\"command\":\"synthetic command\"}"), TestContext.Current.CancellationToken));
        else await Assert.ThrowsAsync<CryptographicException>(() => conch.PostAsync("/jobs/start", new JsonObjectPayload("{\"command\":\"synthetic command\"}"), TestContext.Current.CancellationToken));
        Assert.Equal(scenario is "challenge" or "oversized" ? 0 : 1, posts);
        Assert.Equal(1, handshakes);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
