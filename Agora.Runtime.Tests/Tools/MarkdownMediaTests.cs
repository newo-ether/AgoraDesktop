using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Agora.Storage;
using SkiaSharp;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class MarkdownMediaTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Url = "https://images.example.test/pixel?a=1&b=2";
    private const string Image = "![alt](" + Url + ")";

    [Fact]
    public void AnswerMediaRecognizesDrivePathsButGrantsNoFileAccess()
    {
        Assert.True(MarkdownMedia.IsImage("C:/media/example.png"));
        Assert.Null(MarkdownMedia.ManagedCopy("C:/media", "C:/media/example.png", []));
        Assert.False(MarkdownMedia.IsImage("C:/../outside.png"));
        Assert.False(MarkdownMedia.IsImage("file:///C:/private.png"));
        Assert.False(MarkdownMedia.IsImage("/home/agora/clip.mp4"));
        Assert.Equal("/home/agora/clip.mp4", MarkdownMedia.VideoBlock("<video src=\"/home/agora/clip.mp4\"></video>"));
        Assert.Null(MarkdownMedia.VideoBlock("example /home/agora/clip.mp4"));
        Assert.Null(MarkdownMedia.VideoBlock("file:///C:/private.mp4"));
    }

    private static byte[] Pixels(SKColor color)
    {
        using var bmp = new SKBitmap(3, 2);
        bmp.Erase(color);
        using var png = bmp.Encode(SKEncodedImageFormat.Png, 90);
        return png.ToArray();
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Count;
        internal Func<int, HttpResponseMessage> Response = n => new(HttpStatusCode.OK)
            { Content = new ByteArrayContent(Pixels(n == 1 ? SKColors.Blue : SKColors.Red)) };
        internal TaskCompletionSource? Gate;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int count = Interlocked.Increment(ref Count);
            Started.TrySetResult();
            if (Gate != null) await Gate.Task.WaitAsync(token);
            if (request.Headers.Authorization != null || request.Headers.Contains("Cookie") || request.Headers.Referrer != null)
                throw new InvalidOperationException();
            return Response(count);
        }
    }

    [Fact]
    public async Task ReopeningAndLosingCommittedBytesNeverRecontactsSource()
    {
        var paths = DesktopRuntimeTests.Paths();
        var body = "![ignored](shell://bad) ![media](https://x.test/a.mp4) [link](" + Url + ") " +
            "\n\n" + Image + "\n\n" + Image;
        string first, second;
        await using (var runtime = new DesktopRuntime(paths))
        {
            using var handler = new Handler();
            await using var scope = runtime.MarkdownMedia.WithTransport(handler);
            first = Assert.IsType<string>(await scope.LoadAsync("c", "m", "answer", 0, 0, Url, Token, body));
            second = Assert.IsType<string>(await scope.LoadAsync("c", "m", "answer", 0, 1, Url, Token, body));
            Assert.NotEqual(first, second);
            Assert.Equal(Pixels(SKColors.Blue), File.ReadAllBytes(first));
            Assert.Equal(Pixels(SKColors.Red), File.ReadAllBytes(second));
            Assert.Equal(second, await scope.LoadAsync("c", "m", "answer", body.LastIndexOf(Image, StringComparison.Ordinal),
                0, Url, Token, body));
            Assert.Equal(2, handler.Count);
            File.Delete(second);
        }
        await using var reopened = new DesktopRuntime(paths);
        using var next = new Handler();
        await using var cache = reopened.MarkdownMedia.WithTransport(next);
        Assert.Equal(first, await cache.LoadAsync("c", "m", "answer", 0, 0, Url, Token, body));
        Assert.Null(await cache.LoadAsync("c", "m", "answer", 0, 1, Url, Token, body));
        Assert.Equal(0, next.Count);
        Assert.NotEqual(first, await cache.LoadAsync("c", "m", "segment:0", 0, 0, Url, Token, Image));
        Assert.Equal(1, next.Count);
    }

    [Fact]
    public async Task AnAdmittedReadSurvivesTheFirstViewer()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var handler = new Handler { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var scope = runtime.MarkdownMedia.WithTransport(handler);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = scope.LoadAsync("c", "m", "answer", 0, 0, Url, cancel.Token, Image);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var next = scope.LoadAsync("c", "m", "answer", 0, 0, Url, Token, Image + "\n\nmore");
        handler.Gate.SetResult();
        Assert.NotNull(await next);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task ClosingTheOwnerCancelsOutstandingReadsWithoutCommitting()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var handler = new Handler { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var scope = runtime.MarkdownMedia.WithTransport(handler);
        var read = scope.LoadAsync("c", "m", "answer", 0, 0, Url, Token, Image);
        try { await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token); }
        finally { await scope.DisposeAsync(); }
        Assert.Null(await read);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(runtime.Paths.Root, "markdown-media")));
    }

    [Fact]
    public async Task OnlyParsedImagesAreAdmittedAndBadReadsCanRetry()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var handler = new Handler
        {
            Response = n => n switch
            {
                1 => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://127.0.0.1/private") } },
                2 => new(HttpStatusCode.OK) { Content = new StringContent("<svg/>") },
                3 => new(HttpStatusCode.OK) { Content = new ByteArrayContent([0]) { Headers = { ContentLength = 20971521 } } },
                _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Pixels(SKColors.Red)) }
            }
        };
        await using var scope = runtime.MarkdownMedia.WithTransport(handler);
        Task<string?> Read(string body, string url = Url) => scope.LoadAsync("c", "m", "answer", 0, 0, url, Token, body);
        foreach (var source in new[] { Url, "~~~markdown\n" + Image + "\n~~~", "$$" + Image + "$$",
            "[" + Url + "](" + Url + ")", "!" + "[wrong](https://other.test)", "\u0060" + Image + "\u0060" })
            Assert.Null(await Read(source));
        foreach (var url in new[] { "http://127.0.0.1/x", "https://[::1]/x", "https://test:secret@example.test/x",
            "http://192.168.1.23/a", "file:///C:/private.png", "javascript:ignored", "shell://bad", "shell://bad/%FF" })
            Assert.Null(await Read($"![]({url})", url));
        Assert.Equal(0, handler.Count);
        for (int i = 0; i < 3; i++) Assert.Null(await Read(Image));
        Assert.NotNull(await Read($"![alt][ref]\n\n[ref]: {Url}"));
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task LocalPathsAreRestrictedToPriorManagedCopies()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var root = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName;
        string copy = Path.Combine(root, "test space.png"), outside = Path.Combine(runtime.Paths.Root, "other.png");
        File.WriteAllBytes(copy, Pixels(SKColors.Blue));
        File.WriteAllBytes(outside, Pixels(SKColors.Red));
        static string Local(string file) => "shell://" + Uri.EscapeDataString(LocalShellTools.ServerName) + "/" + file.TrimStart('/').Replace('\\', '/').Replace(" ", "%20");
        var user = new StoredMessage("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(new { images = new[] { copy, outside } })));
        var row = new StoredMessage("m", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.Success, 2);
        Task<string?> Load(string file, StoredMessage[] branch) => runtime.MarkdownMedia.LoadAsync("c", "m",
            "answer", 0, 0, Local(file), Token, $"![]({Local(file)})", branch);
        Assert.Null(await Load(outside, [user, row]));
        Assert.Null(await Load(copy, [row, user]));
        string result = Assert.IsType<string>(await Load(copy, [user, row]));
        File.Delete(copy);
        Assert.Equal(result, await Load(copy, [user, row]));
        Assert.Equal(Pixels(SKColors.Blue), File.ReadAllBytes(result));
    }

    [Fact]
    public async Task WebUiRequiresSessionAndExactStoredOccurrenceBeforeServingTheNativeSnapshot()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        const string url = "shell://Local%20Windows/D:/fixture.png";
        const string clip = "/home/agora/clip.mp4";
        const string body = "text\n\n![](" + url + ")\n\n![clip](" + clip + ")";
        var history = Path.Combine(runtime.Paths.Root, "history.json");
        await File.WriteAllTextAsync(history, JsonSerializer.Serialize(new[]
        {
            new { uuid = "c", name = "Media", chat_messages = new[]
            {
                new { uuid = "u", sender = "human", text = body },
                new { uuid = "m", sender = "assistant", text = body }
            }}
        }), Token);
        using var prepared = await ExternalHistory.PrepareAsync(history, true, Path.Combine(runtime.Paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);
        var chat = Assert.Single(runtime.Store.ReadConversations()).Id;
        var messages = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot(chat)!);
        var model = messages.Single(m => m.Role == StoredMessageRole.Model);
        var user = messages.Single(m => m.Role == StoredMessageRole.User);
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "view.png");
        var bytes = Pixels(SKColors.Blue);
        await File.WriteAllBytesAsync(copy, bytes, Token);
        var view = new StoredMessage(model.Id, chat, user.Id, "r", 1, StoredMessageRole.Model, StoredMessageStatus.Success, 2,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(new { segments = new[]
            {
                new { type = "tool", toolName = "file_view_image", toolImages = new[] { new { path = copy } },
                    toolResult = JsonSerializer.Serialize(new { server = "Local Windows", path = "D:/fixture.png" }) }
            }})));
        Assert.NotNull(await runtime.MarkdownMedia.LoadAsync(chat, model.Id, "answer", 0, 0, url, Token, body, [view]));
        File.Delete(copy);
        var transfers = runtime.MarkdownMedia.Transfers = new AnswerTransfers(runtime.Store, runtime.Paths.Root, () => null);
        void Seed(int kind, byte[] content)
        {
            var source = Path.Combine(runtime.Paths.Root, $"media-{kind}.part");
            File.WriteAllBytes(source, content);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
            var work = new AnswerTransfers.Pending(new("root", "wire", model.Id, chat, true), kind,
                AnswerTransfers.Slot(kind, 0, clip), new());
            Assert.NotNull(transfers.Accept(work, new SyncBlob(digest, content.Length, source)));
        }
        Seed(AnswerTransfers.Poster, bytes);
        byte[] original = [1, 2, 3, 4, 5, 6, 7, 8];
        Seed(AnswerTransfers.Video, original);
        var service = runtime.RemoteServices.WebUi;
        const string password = "test-media-5500";
        await service.SetPasswordAsync(password);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await service.SetPortAsync(port);
        await service.SetHttpsAsync(false);
        await service.SetEnabledAsync(true);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(Assert.Single(service.Addresses)) };
        string route = $"api/markdown-images/{chat}/{model.Id}?link={Uri.EscapeDataString(url)}";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, Token)).StatusCode);
        (await client.PostAsJsonAsync("api/login", new { password }, Token)).EnsureSuccessStatusCode();
        string videoRoute = $"api/markdown-videos/{chat}/{model.Id}?link={Uri.EscapeDataString(clip)}";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(videoRoute + "&preview=local", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(videoRoute + "&preview=other", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(videoRoute.Replace(model.Id, user.Id), Token)).StatusCode);
        Assert.Equal(bytes, await client.GetByteArrayAsync(videoRoute + "&preview=poster", Token));
        using var range = new HttpRequestMessage(HttpMethod.Get, videoRoute);
        range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(2, 5);
        using var response = await client.SendAsync(range, Token);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(original[2..6], await response.Content.ReadAsByteArrayAsync(Token));
        var picture = await client.GetAsync(route + "&ordinal=0&start=6&document=answer", Token);
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes, await picture.Content.ReadAsByteArrayAsync(Token));
        foreach (string invalid in new[] { route + "&ordinal=1", route + "&ordinal=-1", route + "&start=7",
            route + "&document=segment:0", route + "&document=unknown", route + "&link=other", route + "x",
            route.Replace(model.Id, user.Id) })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(invalid, Token)).StatusCode);
    }

    [Fact]
    public async Task ConchOnlyReadsAnEnabledTargetAndKeepsTheWindowsPath()
    {
        string? path = null;
        using var fixture = new ConchFixture { Respond = (_, item) =>
        {
            path = item.GetProperty("path").GetString();
            return new { data = Convert.ToBase64String(Pixels(SKColors.Blue)) };
        }};
        using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.SaveConch(new("server", "Test PC", new Uri("http://127.0.0.1:1/"), true), ConchFixture.Credential);
        const string url = "shell://Test%20PC/D:/one%20two.png";
        var row = new StoredMessage("m", "c", null, "r", 0, StoredMessageRole.Model, StoredMessageStatus.Success, 1);
        Task<string?> Read() => runtime.MarkdownMedia.LoadAsync("c", "m", "answer", 0, 0, url, Token, $"![]({url})", [row]);
        runtime.Settings.Update(root => root["shellEnabled"] = false);
        Assert.Null(await Read());
        Assert.Empty(fixture.Paths);
        runtime.Settings.Update(root => root["shellEnabled"] = true);
        Assert.NotNull(await Read());
        Assert.Equal("D:/one two.png", path);
        Assert.Equal("/file/image", Assert.Single(fixture.Paths));
    }
}
