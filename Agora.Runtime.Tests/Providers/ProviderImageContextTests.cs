using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderImageContextTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6yZkAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(ProviderProtocol.OpenAiChat)]
    [InlineData(ProviderProtocol.OpenAiResponses)]
    [InlineData(ProviderProtocol.Anthropic)]
    [InlineData(ProviderProtocol.Gemini)]
    [InlineData(ProviderProtocol.Ollama)]
    public async Task OwnedImageBytesAndAdjacentTextProjectAcrossAllProtocols(ProviderProtocol protocol)
    {
        var paths = DesktopRuntimeTests.Paths();
        string media = Path.Combine(paths.Root, "media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media, "image.bin"); await File.WriteAllBytesAsync(image, Png, Token);
        var graph = Graph(image);
        var configuration = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/test"), "model", protocol: protocol)
            .WithMediaRoot(media).WithSystemPrompt(_ => ValueTask.FromResult<string?>(null))
            .WithConnection(new Uri("http://127.0.0.1:1/test"), "model", null, _ => ValueTask.FromResult<string?>(null))
            .WithProtocolOptions(JsonObjectPayload.Empty, protocol);
        var request = await OpenAiChatContext.CompileAsync(graph, "next", configuration, Token);
        var payload = request.Payload;
        string expected = Convert.ToBase64String(Png);
        switch (protocol)
        {
            case ProviderProtocol.OpenAiChat:
                var chat = payload.GetProperty("messages")[0].GetProperty("content");
                Assert.Equal("question", chat[0].GetProperty("text").GetString());
                Assert.Equal("data:image/png;base64," + expected, chat[1].GetProperty("image_url").GetProperty("url").GetString());
                Assert.Equal("next", payload.GetProperty("messages")[1].GetProperty("content").GetString());
                break;
            case ProviderProtocol.OpenAiResponses:
                var response = payload.GetProperty("input")[0].GetProperty("content");
                Assert.Equal("input_text", response[0].GetProperty("type").GetString());
                Assert.Equal("data:image/png;base64," + expected, response[1].GetProperty("image_url").GetString());
                Assert.Equal("auto", response[1].GetProperty("detail").GetString());
                Assert.Equal("next", payload.GetProperty("input")[1].GetProperty("content").GetString());
                break;
            case ProviderProtocol.Anthropic:
                var anthropic = payload.GetProperty("messages")[0].GetProperty("content");
                Assert.Equal("image", anthropic[1].GetProperty("type").GetString());
                Assert.Equal("image/png", anthropic[1].GetProperty("source").GetProperty("media_type").GetString());
                Assert.Equal(expected, anthropic[1].GetProperty("source").GetProperty("data").GetString());
                Assert.Equal("next", anthropic[2].GetProperty("text").GetString());
                break;
            case ProviderProtocol.Gemini:
                var gemini = payload.GetProperty("contents")[0].GetProperty("parts");
                Assert.Equal("image/png", gemini[1].GetProperty("inlineData").GetProperty("mimeType").GetString());
                Assert.Equal(expected, gemini[1].GetProperty("inlineData").GetProperty("data").GetString());
                Assert.Equal("next", gemini[2].GetProperty("text").GetString());
                break;
            case ProviderProtocol.Ollama:
                var ollama = payload.GetProperty("messages")[0];
                Assert.Equal("question", ollama.GetProperty("content").GetString());
                Assert.Equal("next", payload.GetProperty("messages")[1].GetProperty("content").GetString());
                Assert.Equal(expected, Assert.Single(ollama.GetProperty("images").EnumerateArray()).GetString());
                break;
        }
        Assert.DoesNotContain(image, payload.GetRawText());
        Assert.Equal(image, graph.Messages[0].Payload.Element.GetProperty("images")[0].GetString());
    }

    [Fact]
    public async Task ForeignMissingAndInvalidBytesNeverBecomeProviderImages()
    {
        var paths = DesktopRuntimeTests.Paths();
        string media = Path.Combine(paths.Root, "media"); Directory.CreateDirectory(media);
        string foreign = Path.Combine(paths.Root, "outside.png"); await File.WriteAllBytesAsync(foreign, Png, Token);
        string bad = Path.Combine(media, "bad.png"); await File.WriteAllTextAsync(bad, "private nonimage bytes", Token);
        var configuration = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/test"), "model").WithMediaRoot(media);
        foreach (string path in new[] { foreign, bad, Path.Combine(media, "missing.png"), "https://example.invalid/image.png" })
        {
            var request = await OpenAiChatContext.CompileAsync(Graph(path), "next", configuration, Token);
            string serialized = request.Payload.GetRawText();
            Assert.Contains("[Attachment unavailable]", serialized);
            Assert.DoesNotContain("base64", serialized);
            Assert.DoesNotContain("private nonimage bytes", serialized);
        }
    }

    [Fact]
    public async Task EstimationDoesNotReadImageBytesAndOversizedDispatchFailsBeforeNetwork()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        string media = Path.Combine(paths.Root, "media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media, "oversized.png");
        using (var file = File.Create(image)) file.SetLength(20 * 1024 * 1024 + 1);
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
        {
            SqliteStorageSchemaTests.Sql(raw, "INSERT INTO conversations VALUES('c','image','model',1,1,0,'{}'); INSERT INTO runs VALUES('r','c',NULL,2,0,1,2,NULL,2,0,NULL,'{}')");
            using var command = raw.CreateCommand();
            command.CommandText = "INSERT INTO messages VALUES('u','c',NULL,'r',0,NULL,0,4,1,NULL,$p); INSERT INTO message_selections VALUES('c',NULL,'u'); INSERT INTO run_selections VALUES('c',NULL,'r')";
            command.Parameters.AddWithValue("$p", JsonSerializer.Serialize(new { text = "question", images = new[] { image } })); command.ExecuteNonQuery();
        }
        var configuration = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/test"), "model").WithMediaRoot(media);
        using (var exclusive = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True((await runtime.EstimateContextAsync("c", configuration, Token)).MessageTokens >= 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAiChatContext.CompileAsync(runtime.Store.ReadSnapshot("c")!, "u", configuration, Token));
    }

    [Fact]
    public async Task ImportedImageConversationContinuesThroughRuntimeWithExactBytes()
    {
        var sourcePaths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(sourcePaths.Root);
        string media = Path.Combine(sourcePaths.Root, "media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media, "source.png"); await File.WriteAllBytesAsync(image, Png, Token);
        string file = Path.Combine(sourcePaths.Root, "images.agora");
        using (var source = NativeConversationArchiveTests.Seed(sourcePaths.Database))
        {
            using var raw = SqliteStorageSchemaTests.Open(sourcePaths.Database);
            using var command = raw.CreateCommand();
            command.CommandText = "UPDATE messages SET payload=json_set(payload,'$.images',json($images)) WHERE id='u'";
            command.Parameters.AddWithValue("$images", JsonSerializer.Serialize(new[] { image })); command.ExecuteNonQuery();
            NativeConversationArchive.Export(source, file, Path.Combine(sourcePaths.Root, "archive-work"), Token, mediaRoot: media);
        }
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"continued\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var archive = new NativeArchive(file, Token);
        await runtime.ImportConversationsAsync(archive, false, Token);
        var run = await runtime.SendAsync("c", "continue", new(server.Endpoint, "model"), token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), wire.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal(1, server.RequestCount);
    }

    private static DurableGraphSnapshot Graph(string image) => new(new StoredConversation("c", "image", "model", 1, 1), [],
    [
        new StoredMessage("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text = "question", images = new[] { image } }))),
        new StoredMessage("next", "c", "u", "r", 1, StoredMessageRole.User, StoredMessageStatus.Success, 2,
            payload: new JsonObjectPayload("{\"text\":\"next\"}"))
    ], [], []);
}
