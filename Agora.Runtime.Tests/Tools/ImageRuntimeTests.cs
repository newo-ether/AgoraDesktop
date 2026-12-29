using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using SkiaSharp;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ImageRuntimeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] Raster(int width = 12, int height = 8)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(new SKColor(50, 80, 120, 100));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class Wire(Func<HttpRequestMessage, string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        internal readonly List<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            Bodies.Add(body);
            return reply(request, body);
        }
    }

    private static HttpResponseMessage Stream(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: " + text + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage Answer(string value) => Stream(JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { content = value }, finish_reason = "stop" } }
    }));

    private static HttpResponseMessage Tool(string name, object arguments) => Stream(JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { tool_calls = new[] {
            new { index = 0, id = "c", type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
        } }, finish_reason = "tool_calls" } }
    }));

    private static OpenAiChatConfiguration Configure(DesktopRuntime runtime, bool transcribe)
    {
        runtime.SaveProvider(new("Mock", ProviderProtocol.OpenAiChat, "https://mock.invalid/v1", false, ["main", "vision", "gpt-image"]));
        runtime.SetEnabledModels([new("Mock", "main"), new("Mock", "vision")]);
        runtime.Settings.Update(root =>
        {
            root["imageGenEnabled"] = true;
            root["imageGenModel"] = "Mock:gpt-image";
            root["imageTranscriptionEnabled"] = transcribe;
            root["imageTranscriptionEnabledModels"] = new JsonArray("Mock:main");
            root["imageTranscriptionModel"] = "Mock:vision";
            root["imageTranscriptionPrompt"] = "Read all text.";
        });
        return runtime.ReadChatModels("Mock:main").Configuration!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerationStoresPreparedToolImageAndPublishesEitherLocalPathOrImage(bool local)
    {
        int chat = 0;
        using var wire = new Wire((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    data = new[] { new { b64_json = Raster(260, 130) } }
                })) };
            return ++chat == 1 ? Tool("image_generate", new { prompt = "Sea", quality = "high" }) : Answer("ready");
        });
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, false);
        runtime.Settings.Update(root =>
        {
            root["localShellEnabled"] = local;
            root["shellEnabled"] = true;
            root["imageQualityMode"] = "custom";
            root["imageQualityMaxLongEdge"] = 128;
        });
        var run = await runtime.SendAsync("chat", "image", config, token: Token);
        var result = await run!.Completion.WaitAsync(Token);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(3, wire.Bodies.Count);
        Assert.Contains("image_generate", wire.Bodies[0]);
        Assert.Contains("gpt-image", wire.Bodies[1]);
        var graph = runtime.Store.ReadSnapshot("chat")!;
        var model = graph.Messages.First(m => m.Role == StoredMessageRole.Model && m.Payload.Json.Contains("toolImages"));
        var segment = model.Payload.Element.GetProperty("segments")[0];
        var metadata = segment.GetProperty("toolImages")[0];
        Assert.Equal(128, metadata.GetProperty("width").GetInt32());
        Assert.Equal(64, metadata.GetProperty("height").GetInt32());
        var preview = await File.ReadAllBytesAsync(metadata.GetProperty("path").GetString()!, Token);
        if (local)
        {
            using var answer = JsonDocument.Parse(segment.GetProperty("toolResult").GetString()!);
            var path = answer.RootElement.GetProperty("images")[0].GetProperty("path").GetString()!;
            Assert.NotEqual(metadata.GetProperty("path").GetString(), path);
            Assert.Equal(preview, await File.ReadAllBytesAsync(path, Token));
            Assert.DoesNotContain("data:image", wire.Bodies[2]);
        }
        else
        {
            using var message = JsonDocument.Parse(wire.Bodies[2]);
            var last = message.RootElement.GetProperty("messages").EnumerateArray().Last();
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(preview),
                last.GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
        }
    }

    [Fact]
    public async Task TranscriptionUsesSelectedVisionModelAndReusesDescriptionsAcrossContinuations()
    {
        int chat = 0;
        using var wire = new Wire((_, body) => body.Contains("\"model\":\"vision\"")
            ? Answer("readable text") : ++chat == 1 ? Tool("memory_list", new { }) : Answer("finished"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, true);
        var folder = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media"));
        var path = Path.Combine(folder.FullName, "input.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var input = new JsonObjectPayload(JsonSerializer.Serialize(new { text = "Read it", images = new[] { path } }));
        var receipt = await runtime.SendInputOrQueueAsync("chat", input, config, Token);
        var result = await receipt.Run!.Completion.WaitAsync(Token);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(3, wire.Bodies.Count);
        Assert.Contains("data:image/png", wire.Bodies[0]);
        Assert.Contains("Read all text.", wire.Bodies[0]);
        Assert.DoesNotContain("tools", wire.Bodies[0]);
        Assert.All(wire.Bodies.Skip(1), body =>
        {
            Assert.Contains("readable text", body);
            Assert.DoesNotContain("data:image", body);
        });
        Assert.Contains(runtime.Store.ReadSnapshot("chat")!.Messages, m => m.Payload.Json.Contains("\"transcribed\":true"));
    }

    [Fact]
    public async Task UnavailableTranscriptionModelNeverRoutesPixelsToChat()
    {
        using var wire = new Wire((_, _) => Answer("incorrect"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, true);
        runtime.Settings.Update(root => root["imageTranscriptionModel"] = "Missing:model");
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "image.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var receipt = await runtime.SendInputOrQueueAsync("chat",
            new JsonObjectPayload(JsonSerializer.Serialize(new { text = "read", images = new[] { path } })), config, Token);
        Assert.Equal(RunStatus.Failed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        Assert.Empty(wire.Bodies);
        Assert.Contains(runtime.Store.ReadSnapshot("chat")!.Messages,
            m => m.Status == StoredMessageStatus.Error && m.Payload.Json.Contains("Select an available image transcription model."));
    }

    [Theory]
    [InlineData(null, "1024x1024")]
    [InlineData("1536x1024", "1536x1024")]
    public async Task GenerationUsesSavedSizeUnlessToolOverridesIt(string? persisted, string expected)
    {
        int chat = 0;
        using var wire = new Wire((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/images/generations", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    data = new[] { new { b64_json = Raster() } }
                })) };
            return ++chat switch
            {
                1 => Tool("image_generate", new { prompt = "test one" }),
                3 => Tool("image_generate", new { prompt = "test two", size = "1024x1536" }),
                _ => Answer("ok")
            };
        });
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Configure(runtime, false);
        runtime.Settings.Update(root => root["imageGenSize"] = persisted);
        foreach (var size in new[] { expected, "1024x1536" })
        {
            var config = runtime.ReadChatModels("Mock:main").Configuration!;
            var run = await runtime.SendAsync("chat" + chat, "image", config, token: Token);
            Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
            Assert.Equal(size, JsonNode.Parse(wire.Bodies[^2])!["size"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TranscriptionNeedsBothOptInAndTargetMembership(bool enabled, bool targeted)
    {
        using var wire = new Wire((_, _) => Answer("ok"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Configure(runtime, enabled);
        if (!targeted) runtime.Settings.Update(root => root["imageTranscriptionEnabledModels"] = new JsonArray("Mock:other"));
        var config = runtime.ReadChatModels("Mock:main").Configuration!;
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "input.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var input = new JsonObjectPayload(JsonSerializer.Serialize(new { text = "test", images = new[] { path } }));
        var receipt = await runtime.SendInputOrQueueAsync("chat", input, config, Token);
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        var request = JsonNode.Parse(Assert.Single(wire.Bodies))!;
        Assert.Equal("main", request["model"]!.GetValue<string>());
        Assert.Contains("data:image/png", wire.Bodies[0]);
    }

    [Fact]
    public async Task TranscriptionBatchesImagesWithoutChangingWhichModelReceivesThem()
    {
        using var wire = new Wire((_, body) => body.Contains("\"model\":\"vision\"") ? Answer("caption") : Answer("ok"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, true);
        runtime.Settings.Update(r => r["imageTranscriptionBatchSize"] = 2);
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "input.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var input = new JsonObjectPayload(JsonSerializer.Serialize(new { text = "Describe", images = new[] { path, path, path } }));
        var receipt = await runtime.SendInputOrQueueAsync("c", input, config, Token);
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        Assert.Equal(3, wire.Bodies.Count);
        Assert.Equal(2, wire.Bodies[0].Split("data:image/png").Length - 1);
        Assert.Equal(1, wire.Bodies[1].Split("data:image/png").Length - 1);
        Assert.DoesNotContain("data:image/png", wire.Bodies[2]);
        Assert.Equal(2, wire.Bodies[2].Split("caption").Length - 1);
    }

    [Fact]
    public async Task LocalFilePreviewTranscribesViaVisionBeforeChatContinuation()
    {
        string? file = null;
        int count = 0;
        using var wire = new Wire((_, body) => body.Contains("\"model\":\"vision\"") ? Answer("forest")
            : ++count == 1 ? Tool("file_view_image", new { path = file, server = LocalShellTools.ServerName }) : Answer("ok"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, true);
        runtime.Settings.Update(r => { r["localShellEnabled"] = true; r["shellEnabled"] = true; r["shellConfirmEnabled"] = false; });
        file = Path.Combine(runtime.Paths.Root, "source.png");
        await File.WriteAllBytesAsync(file, Raster(), Token);
        var run = await runtime.SendAsync("c", "inspect", config, token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
        Assert.Equal(3, wire.Bodies.Count);
        Assert.Contains("data:image", wire.Bodies[1]);
        Assert.Contains("forest", wire.Bodies[2]);
        Assert.DoesNotContain("data:image", wire.Bodies[2]);
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, m => m.Payload.Json.Contains("toolImages"));
    }

    [Fact]
    public async Task BrokenImageBatchDoesNotPublishPartialArtifacts()
    {
        string root = DesktopRuntimeTests.Paths().Root;
        var config = new OpenAiChatConfiguration(new Uri("https://mock.invalid/v1"), "test").WithMediaRoot(root);
        var input = new AgentToolResult("{}", Images: [
            new ToolImage(Raster(), "image/png", "first", true), new ToolImage([0, 1, 2], "image/png", "second", true)]);
        using (var batch = new ToolImageBatch())
        {
            Assert.True((await batch.PrepareAsync(input, config, true, Token)).IsError);
            Assert.Empty(batch.Metadata);
            batch.Accept();
        }
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ChangedImageToolAccessAndBadReferenceCannotSendGenerationRequest()
    {
        using var wire = new Wire((_, _) => Answer("wrong"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, false);
        var registry = runtime.BuildTools("chat", config, false);
        Task<AgentToolResult> Invoke(object args) => registry.ExecuteAsync(new ProviderToolCall("c", "c", "image_generate",
            JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);
        Assert.True((await Invoke(new { prompt = "draw", n = 5 })).IsError);
        Assert.True((await Invoke(new { prompt = "draw", mask = new { server = "no", path = "/missing" } })).IsError);
        Assert.True((await Invoke(new { prompt = "draw", images = new[] { new { server = LocalShellTools.ServerName, path = "/missing" } } })).IsError);
        await runtime.SetChatToolGroupAsync("chat", "image", false);
        Assert.True((await Invoke(new { prompt = "draw" })).IsError);
        Assert.Empty(wire.Bodies);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("rotate")]
    [InlineData("remove")]
    [InlineData("anonymous")]
    [InlineData("unchanged")]
    public async Task ImageToolCannotSwitchCredentialsAfterItWasOffered(string change)
    {
        string? authorization = null;
        using var wire = new Wire((request, _) =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { data = new[] { new { b64_json = Raster() } } }))
            };
        });
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, false);
        if (change != "anonymous") runtime.SetProviderKey("Mock", "first");
        var tools = runtime.BuildTools("chat", config, false);
        if (change == "replace")
        {
            runtime.DeleteProvider("Mock");
            Configure(runtime, false);
            runtime.SetProviderKey("Mock", "first");
        }
        if (change == "rotate") runtime.SetProviderKey("Mock", "second");
        if (change == "remove") runtime.SetProviderKey("Mock", null);
        if (change == "unchanged") runtime.SetFetchedModels("Mock", ["other"]);
        var result = await tools.ExecuteAsync(new ProviderToolCall("draw", "draw", "image_generate",
            """{"prompt":"example"}""", JsonSerializer.SerializeToElement(new { })), Token);
        if (change is "anonymous" or "unchanged")
        {
            Assert.False(result.IsError);
            Assert.Single(wire.Bodies);
            Assert.Equal(change == "anonymous" ? null : "Bearer first", authorization);
        }
        else
        {
            Assert.True(result.IsError);
            Assert.Empty(wire.Bodies);
        }
    }

    [Fact]
    public async Task TranscriptionRejectsRecreatedConnectionDuringCheckpointBeforeSendingPixels()
    {
        using var wire = new Wire((_, _) => Answer("unexpected"));
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, true);
        var session = runtime.Host.OpenConversation("chat");
        bool replaced = false;
        session.BeforeCheckpointWrite = () =>
        {
            session.BeforeCheckpointWrite = null;
            runtime.DeleteProvider("Mock");
            Configure(runtime, true);
            replaced = true;
        };
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "image.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var receipt = await runtime.SendInputOrQueueAsync("chat",
            new JsonObjectPayload(JsonSerializer.Serialize(new { text = "read", images = new[] { path } })), config, Token);
        Assert.Equal(RunStatus.Failed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        Assert.True(replaced);
        Assert.Empty(wire.Bodies);
    }

    [Fact]
    public async Task ReferenceReadRechecksPermissionBeforeSendingPixels()
    {
        using var wire = new Wire((_, _) => Answer("unexpected"));
        using var http = new HttpClient(wire);
        var input = JsonSerializer.SerializeToElement(new
        {
            prompt = "edit", images = new[] { new { server = "example", path = "/sample" } }
        });
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool current = true;
        var pending = ImageGenerationApi.GenerateAsync(http,
            new("Mock", "https://mock.example/v1", "image", false, "1024x1024"), null, input, new(),
            (_, _, token) => { reading.TrySetResult(); return release.Task.WaitAsync(token); },
            () => false, Token, () => { if (!current) throw new InvalidDataException("revoked"); });
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        current = false;
        release.SetResult(Raster());
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        Assert.Equal("revoked", failure.Message);
        Assert.Empty(wire.Bodies);
    }

    [Fact]
    public async Task AccountImageSelectionPreservesSettingsAndVisionWithoutUsingAnImportedImageAddress()
    {
        var calls = new List<(string Host, string? Key)>();
        using var wire = new Wire((request, _) =>
        {
            var key = request.Headers.TryGetValues(DeepSeekAccount.TokenHeader, out var values) ? values.Single() : null;
            calls.Add((request.RequestUri!.Host, key));
            return Answer("description");
        });
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = Configure(runtime, false);
        const string account = DeepSeekAccount.ProviderDisplayName;
        var credentials = new MemoryOAuthCredentialStore();
        credentials.Write("""{"token":"example"}""");
        runtime.SetAccountsForTest(deepSeek: new DeepSeekAccount(credentials, http, "1.0", "https://platform.example"));
        runtime.SaveProvider(runtime.GetProvider(account)! with { BaseUrl = "https://override.example/v1" });
        var image = new DesktopModelReference(account, "vision");
        runtime.SetFetchedModels(account, [image.Model]);
        runtime.SetEnabledModels([.. runtime.ReadEnabledModels(), image]);
        runtime.Settings.Update(root => root["imageGenModel"] = image.Prefixed);
        Assert.Contains(image, runtime.ImageGenerationModels());
        Assert.NotNull(runtime.ReadChatModels(image.Prefixed).Configuration?.AccountTransport);
        var tools = runtime.BuildTools("chat", config, false);
        var result = await tools.ExecuteAsync(new ProviderToolCall("draw", "draw", "image_generate",
            """{"prompt":"example"}""", JsonSerializer.SerializeToElement(new { })), Token);
        Assert.True(result.IsError);
        Assert.Contains("account", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(wire.Bodies);
        Assert.Equal(image.Prefixed, runtime.Settings.Read().Element.GetProperty("imageGenModel").GetString());
        runtime.Settings.Update(root =>
        {
            root["imageTranscriptionEnabled"] = true;
            root["imageTranscriptionModel"] = image.Prefixed;
        });
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "input.png");
        await File.WriteAllBytesAsync(path, Raster(), Token);
        var receipt = await runtime.SendInputOrQueueAsync("chat",
            new JsonObjectPayload(JsonSerializer.Serialize(new { text = "read", images = new[] { path } })), config, Token);
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        Assert.Equal([("api.deepseek.com", "example"), ("mock.invalid", (string?)null)], calls);
        Assert.Contains("data:image/png", wire.Bodies[0]);
        Assert.DoesNotContain("data:image", wire.Bodies[1]);
    }

    [Theory]
    [InlineData("Mock", false, "/v1/images/edits")]
    [InlineData("OpenRouter", false, "/v1/images")]
    [InlineData("Gemini", true, "/v1/models/img:generateContent")]
    public async Task ReferenceEditUsesProtocolRouteAndDropsThoughtImages(string provider, bool gemini, string path)
    {
        var image = Raster();
        Uri? endpoint = null;
        using var wire = new Wire((req, _) =>
        {
            endpoint = req.RequestUri;
            object data = gemini
                ? new { candidates = new[] { new { content = new { parts = new object[] {
                    new { thought = true, inlineData = new { mimeType = "image/png", data = "ignored" } },
                    new { inlineData = new { mimeType = "image/png", data = image } } } } } } }
                : new { data = new[] { new { b64_json = image } } };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) };
        });
        using var http = new HttpClient(wire);
        var input = JsonSerializer.SerializeToElement(new { prompt = "edit", images = new[] { new { server = "test", path = "/sample" } } });
        bool authorized = false;
        var result = await ImageGenerationApi.GenerateAsync(http, new(provider, "https://unit.invalid/v1", "img", gemini, "1024x1024"),
            "synthetic", input, new(), (_, _, _) => Task.FromResult(image), () => false, Token, () => authorized = true);
        Assert.True(authorized);
        Assert.Equal(path, endpoint!.AbsolutePath);
        Assert.Contains(gemini ? "inlineData" : "image[]", Assert.Single(wire.Bodies));
        Assert.Equal(image, Assert.Single(result.Images!).Bytes);
    }
}
