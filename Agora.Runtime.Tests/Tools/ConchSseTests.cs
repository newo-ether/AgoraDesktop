using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConchSseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("ok")]
    [InlineData("nonzero")]
    [InlineData("error")]
    [InlineData("duplicate")]
    [InlineData("gap")]
    [InlineData("kind")]
    [InlineData("post-terminal")]
    [InlineData("missing-terminal")]
    [InlineData("missing-data")]
    [InlineData("unknown")]
    [InlineData("comment")]
    [InlineData("bad-exit")]
    [InlineData("bad-stream")]
    [InlineData("bad-boolean")]
    [InlineData("invalid-json")]
    [InlineData("cross-request")]
    [InlineData("wire-limit")]
    [InlineData("invalid-utf8")]
    [InlineData("output-limit")]
    [InlineData("unsigned-error")]
    [InlineData("signed-error")]
    [InlineData("content-type")]
    public async Task ExecuteAuthenticatesFramesAndRejectsIncompleteOrReorderedStreamsWithoutReplay(string scenario)
    {
        using var fixture = new Fixture(scenario);
        using var http = new HttpClient(fixture);
        var client = new ConchClient(http, new Uri("http://127.0.0.1:1/"), Fixture.Credential);
        var deltas = new List<string>();
        var execute = client.ExecuteAsync(new JsonObjectPayload("{\"command\":\"synthetic command\",\"workdir\":\"remote\",\"timeout_ms\":1000}"),
            delta => { deltas.Add(delta); return Task.CompletedTask; }, Token);
        if (scenario is "ok" or "nonzero" or "error" or "output-limit")
        {
            var result = await execute;
            Assert.Equal(scenario == "error" ? null : scenario == "nonzero" ? 7 : 0, result.ExitCode);
            Assert.Equal(scenario == "error", result.TimedOut);
            if (scenario == "error") Assert.Equal("synthetic timeout", result.ErrorMessage);
            else Assert.Null(result.ErrorMessage);
            if (scenario == "output-limit")
            {
                Assert.True(Encoding.UTF8.GetByteCount(string.Concat(deltas)) <= 1048576);
                Assert.DoesNotContain('\ufffd', result.Output);
                Assert.Contains("truncated", result.WarningMessage);
            }
            else
            {
                Assert.Equal("first\nsecond", result.Output);
                Assert.Equal(new[] { "first\n", "second\n" }, deltas);
                Assert.Equal("synthetic warning", result.WarningMessage);
            }
        }
        else if (scenario == "cross-request") await Assert.ThrowsAsync<AuthenticationTagMismatchException>(async () => await execute);
        else if (scenario == "unsigned-error") await Assert.ThrowsAsync<CryptographicException>(async () => await execute);
        else if (scenario == "signed-error") await Assert.ThrowsAsync<IOException>(async () => await execute);
        else if (scenario == "invalid-utf8") await Assert.ThrowsAsync<DecoderFallbackException>(async () => await execute);
        else await Assert.ThrowsAsync<InvalidDataException>(async () => await execute);
        Assert.Equal(1, fixture.Posts);
        Assert.Equal(1, fixture.Handshakes);
    }

    [Fact]
    public async Task OutputArrivesBeforeTerminalAndCancellationDoesNotReplay()
    {
        using var fixture = new Fixture("hold");
        using var http = new HttpClient(fixture);
        var client = new ConchClient(http, new Uri("http://127.0.0.1:1/"), Fixture.Credential);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var output = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = client.ExecuteAsync(new JsonObjectPayload("{\"command\":\"synthetic\",\"timeout_ms\":1000}"),
            delta => { output.TrySetResult(delta); return Task.CompletedTask; }, cancellation.Token);
        Assert.Equal("first\n", await output.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(1, fixture.Posts);
    }

    private sealed class Fixture(string scenario) : HttpMessageHandler
    {
        internal const string Credential = "synthetic-sse-session";
        private readonly IConchKeyPair key = ExecutionPlatform.Current.NewKeyPair();
        internal int Posts, Handshakes;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Handshakes++;
                string challenge = request.RequestUri!.Query["?challenge=".Length..];
                string nonce = ConchCrypto.Nonce(), pub = ConchCrypto.Encode(key.PublicKey);
                const string features = "hkdf-extract-v2,response-auth-v1,sse-sequence-v1,rejection-auth-v1";
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    public_key = pub, nonce, challenge, features, signature = ConchCrypto.Mac(Credential, nonce + "|" + pub),
                    features_signature = ConchCrypto.Mac(Credential, nonce + "|conch-handshake-v2|" + pub + "|" + challenge + "|" + features)
                })) };
            }
            Posts++;
            Assert.Equal("/execute", request.RequestUri!.AbsolutePath);
            string encrypted = await request.Content!.ReadAsStringAsync(token);
            string Header(string name) => request.Headers.GetValues(name).Single();
            string client = Header("X-Client-Public-Key");
            Assert.Equal(ConchCrypto.Mac(Credential, Header("X-Timestamp") + "|POST|/execute|" + ConchCrypto.Hash(Encoding.UTF8.GetBytes(encrypted)) + "|" + Header("X-Nonce") + "|" + client), Header("X-Signature"));
            byte[] session = ConchCrypto.SessionKey(key.Derive(ConchCrypto.Decode(client)));
            try
            {
                using var payload = JsonDocument.Parse(ConchCrypto.Decrypt(session, encrypted));
                Assert.Contains("synthetic", payload.RootElement.GetProperty("command").GetString());
                if (scenario is "signed-error" or "unsigned-error")
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("rejected") };
                    if (scenario == "signed-error") response.Headers.Add("X-Conch-Response-Signature", ConchCrypto.ResponseSignature(session, 403, "rejected"));
                    return response;
                }
                string Frame(string kind, long sequence, JsonObject data)
                {
                    data["_conch_event"] = kind; data["_conch_sequence"] = sequence;
                    string cipher = ConchCrypto.Encrypt(session, Encoding.UTF8.GetBytes(data.ToJsonString()));
                    return "event: " + kind + "\ndata: " + cipher + "\n\n";
                }
                string first = Frame("line", 0, new() { ["line"] = scenario == "output-limit" ? string.Concat(Enumerable.Repeat("\U0001f642", 262145)) : "first", ["stream"] = "stdout" });
                string second = Frame("line", scenario == "duplicate" ? 0 : scenario == "gap" ? 2 : 1, new() { ["line"] = "second", ["stream"] = scenario == "bad-stream" ? "unknown" : "stderr" });
                string warning = Frame("warning", 2, new() { ["message"] = "synthetic warning" });
                string terminal = Frame("result", 3, new() { ["exit_code"] = scenario == "nonzero" ? 7 : 0 });
                if (scenario == "bad-exit") terminal = Frame("result", 3, new() { ["exit_code"] = "0" });
                if (scenario is "error" or "bad-boolean") terminal = Frame("error", 3, new() { ["message"] = "synthetic timeout", ["timed_out"] = scenario == "error" ? JsonValue.Create(true) : JsonValue.Create("true") });
                if (scenario == "hold") return new(HttpStatusCode.OK) { Content = new StreamContent(new HoldStream(Encoding.UTF8.GetBytes(first)))
                    { Headers = { ContentType = new("text/event-stream") } } };
                string wire = scenario switch
                {
                    "kind" => first.Replace("event: line", "event: warning", StringComparison.Ordinal) + second + warning + terminal,
                    "post-terminal" => first + second + warning + terminal + terminal,
                    "missing-terminal" => first + second,
                    "missing-data" => "event: result\n\n",
                    "unknown" => "event: unknown\n",
                    "comment" => ": keepalive\n" + first + second + warning + terminal,
                    "invalid-json" => "event: result\ndata: " + ConchCrypto.Encrypt(session, Encoding.UTF8.GetBytes("[]")) + "\n",
                    "cross-request" => "event: result\ndata: " + ConchCrypto.Encrypt(RandomNumberGenerator.GetBytes(32), Encoding.UTF8.GetBytes("{}")) + "\n",
                    "wire-limit" => new string('x', 10 * 1024 * 1024 + 1),
                    _ => first + second + warning + terminal
                };
                HttpContent content = scenario == "invalid-utf8" ? new ByteArrayContent([255, 254, 10]) : new StringContent(wire, Encoding.UTF8, scenario == "content-type" ? "text/plain" : "text/event-stream");
                if (scenario == "invalid-utf8") content.Headers.ContentType = new("text/event-stream");
                return new(HttpStatusCode.OK) { Content = content };
            }
            finally { CryptographicOperations.ZeroMemory(session); }
        }
        protected override void Dispose(bool disposing) { if (disposing) key.Dispose(); base.Dispose(disposing); }
    }

    private sealed class HoldStream(byte[] initial) : Stream
    {
        private int position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (position < initial.Length)
            {
                int count = Math.Min(buffer.Length, initial.Length - position);
                initial.AsMemory(position, count).CopyTo(buffer); position += count; return count;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, token); return 0;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
