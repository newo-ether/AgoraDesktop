using System.Text.Json;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiChatRequestTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:12345/custom/chat/completions?version=test");
    private const string Minimal = "{\"model\":\"synthetic\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"stream\":true}";

    [Fact]
    public async Task CompiledBodyRetainsExactBytesAndEveryNestedOpaqueField()
    {
        const string body = """
            { "model":"synthetic", "stream":true, "temperature":0.70, "max_tokens":256,
              "top_p":0.9, "frequency_penalty":0.2, "presence_penalty":-0.1,
              "enable_thinking":true, "thinking_budget":1200, "reasoning_effort":"high",
              "reasoning":{"enabled":true,"opaque":[1,null,false]}, "opaque":{"nested":{"value":1e3}},
              "messages":[{"role":"system","content":"no hidden suffix"},
                {"role":"user","content":[{"type":"text","text":"picture"},
                  {"type":"image_url","image_url":{"url":"data:image/png;base64,AA==","detail":"high"}}]},
                {"role":"assistant","content":null,"reasoning_content":"retained",
                  "tool_calls":[{"id":"call_1","type":"function","opaque":{"signature":"s"},
                    "function":{"name":"lookup","arguments":"{\"q\":1}"}}]},
                {"role":"tool","tool_call_id":"call_1","content":"result","opaque":true},
                {"role":"user","content":"continue"}],
              "tools":[{"type":"function","function":{"name":"lookup","strict":true,
                "parameters":{"type":"object","additionalProperties":{"anyOf":[{"type":"string"},{"type":"number"}]}}}}] }
            """;
        OpenAiChatRequest frozen;
        using (var document = JsonDocument.Parse(body)) frozen = new(Endpoint, document.RootElement, "synthetic-key");
        using var message = frozen.CreateHttpRequest();
        Assert.Equal(body, await message.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpMethod.Post, message.Method);
        Assert.Equal(Endpoint, message.RequestUri);
        Assert.Equal("application/json", message.Content.Headers.ContentType!.MediaType);
        Assert.Equal("Bearer", message.Headers.Authorization!.Scheme);
        Assert.Equal("synthetic-key", message.Headers.Authorization.Parameter);
        Assert.Contains(message.Headers.Accept, h => h.MediaType == "text/event-stream");
        Assert.DoesNotContain("synthetic-key", frozen.Payload.GetRawText());
        Assert.DoesNotContain("synthetic-key", frozen.ToString());
    }

    [Fact]
    public async Task CallerHeaderMutationAndDisposedMessageCannotChangeFrozenRequest()
    {
        var headers = new Dictionary<string, string> { ["X-Synthetic"] = "original", ["Accept"] = "text/event-stream" };
        using var json = JsonDocument.Parse(Minimal);
        var frozen = new OpenAiChatRequest(Endpoint, json.RootElement, headers: headers);
        headers["X-Synthetic"] = "changed";
        using (var first = frozen.CreateHttpRequest()) { }
        using var second = frozen.CreateHttpRequest();
        Assert.Equal("original", Assert.Single(second.Headers.GetValues("X-Synthetic")));
        Assert.Equal(Minimal, await second.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"model\":\"m\",\"stream\":false,\"messages\":[]}")]
    [InlineData("{\"model\":\"m\",\"stream\":true,\"messages\":[]}")]
    [InlineData("{\"model\":\"m\",\"stream\":true,\"messages\":[{\"role\":\"invalid\",\"content\":\"x\"}]}")]
    [InlineData("{\"model\":\"m\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":42}]}")]
    [InlineData("{\"model\":\"m\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":[42]}]}")]
    public void InvalidCompiledShapesFailLocally(string body)
    {
        using var document = JsonDocument.Parse(body);
        Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, document.RootElement));
    }

    [Theory]
    [InlineData("\"n\":2,")]
    [InlineData("\"n\":\"1\",")]
    [InlineData("\"model\":\"duplicate\",")]
    [InlineData("\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"bad name\"}}],")]
    [InlineData("\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"ok\",\"parameters\":[]}}],")]
    [InlineData("\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"same\"}},{\"type\":\"function\",\"function\":{\"name\":\"same\"}}],")]
    public void AmbiguousOrUnsupportedRequestStructureDoesNotSilentlyChange(string prefix)
    {
        using var document = JsonDocument.Parse("{" + prefix + Minimal[1..]);
        Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, document.RootElement));
    }

    [Theory]
    [InlineData("[{\"role\":\"tool\",\"tool_call_id\":\"orphan\",\"content\":\"r\"}]")]
    [InlineData("[{\"role\":\"assistant\",\"tool_calls\":[{\"type\":\"function\",\"id\":\"a\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]}]")]
    [InlineData("[{\"role\":\"user\",\"content\":\"x\",\"tool_call_id\":\"a\"}]")]
    public void UnpairedToolHistoryFailsBeforeCreatingAnHttpMessage(string messages)
    {
        using var document = JsonDocument.Parse("{\"model\":\"m\",\"stream\":true,\"messages\":" + messages + "}");
        Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, document.RootElement));
    }

    [Theory]
    [InlineData("http://user:secret@localhost/path")]
    [InlineData("https://localhost/path#fragment")]
    [InlineData("file:///local/path")]
    [InlineData("relative/path")]
    public void EndpointMustBeExplicitAndCannotHideCredentials(string endpoint)
    {
        using var document = JsonDocument.Parse(Minimal);
        Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(new Uri(endpoint, UriKind.RelativeOrAbsolute), document.RootElement));
    }

    [Theory]
    [InlineData("bad\r\nAuthorization: injected")]
    [InlineData(" ")]
    public void InvalidCredentialsDoNotAppearInDiagnostics(string token)
    {
        using var document = JsonDocument.Parse(Minimal);
        var error = Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, document.RootElement, token));
        Assert.Equal("Invalid compiled Chat request: invalid bearer credential.", error.Message);
    }

    [Fact]
    public void HeaderInjectionAndTwoAuthenticationOwnersAreRejected()
    {
        using var document = JsonDocument.Parse(Minimal);
        foreach (var headers in new[] {
            new Dictionary<string, string> { ["X-Test"] = "secret\r\nInjected: true" },
            new Dictionary<string, string> { ["Content-Length"] = "1" },
            new Dictionary<string, string> { ["Authorization"] = "Bearer second-secret" } })
        {
            var error = Assert.Throws<ArgumentException>(() => new OpenAiChatRequest(Endpoint, document.RootElement, "first-secret", headers));
            Assert.DoesNotContain("secret\r", error.Message);
            Assert.DoesNotContain("second-secret", error.Message);
        }
    }
}
