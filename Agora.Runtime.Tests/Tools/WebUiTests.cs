using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiTests
{
    private const string Password = "fixture-only-123";
    private const string SampleKey = "sk-local-not-a-real-key";
    private sealed class FakeProvider(bool waitForStop = false) : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            if (waitForStop) return HoldAsync(cancellationToken);
            const string body = """{"choices":[{"delta":{"content":"Synthetic **answer**: \\(x+1\\)"},"finish_reason":"stop"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("data: " + body + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") });
        }

        private static async Task<HttpResponseMessage> HoldAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<string> StartAsync(WebUiService service, bool https = false)
    {
        await service.SetPasswordAsync(Password);
        await service.SetPortAsync(FreePort());
        await service.SetHttpsAsync(https);
        await service.SetEnabledAsync(true);
        Assert.True(service.Enabled);
        var url = Assert.Single(service.Addresses);
        Assert.StartsWith(https ? "https://127.0.0.1:" : "http://127.0.0.1:", url);
        return url;
    }

    private static HttpClient Browser(string url, CookieContainer cookies) =>
        new(new HttpClientHandler { UseProxy = false, CookieContainer = cookies }) { BaseAddress = new Uri(url) };

    private sealed class HeldListener : IAsyncDisposable
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return new(Release.Task);
        }
    }

    [Fact]
    public async Task ShutdownClosesAdmissionBeforeWaitingForEitherListener()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var endpoints = runtime.RemoteServices;
        var held = new HeldListener();
        var web = endpoints.WebUi;
        await StartAsync(web);
        using var session = new FiloSession(runtime);
        using var info = JsonDocument.Parse("""{"op":"info"}""");
        await session.DispatchAsync(info.RootElement, token);
        endpoints.WatchFilo(_ => held);
        endpoints.WatchFilo(_ => throw new InvalidOperationException("second listener"));
        try
        {
            var closing = endpoints.CloseAsync();
            Assert.False(closing.IsCompleted);
            Assert.Same(closing, endpoints.CloseAsync());
            Assert.Equal(1, held.Disposals);
            Assert.Throws<ObjectDisposedException>(() => endpoints.WebUi);
            Assert.Throws<ObjectDisposedException>(() => endpoints.WatchFilo(_ => held));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.DispatchAsync(info.RootElement, token));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => web.SetEnabledAsync(true));
            Assert.False(web.Enabled);
            Assert.Empty(runtime.Store.ReadGeneratingConversations());
        }
        finally { held.Release.TrySetResult(); }
        await endpoints.CloseAsync().WaitAsync(token);
        Assert.Equal(1, held.Disposals);
    }

    [Fact]
    public async Task WebUiIsExplicitLocalAndUsesThePresentedCertificate()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var provider = new HttpClient(new FakeProvider());
        string fingerprint;
        await using (var runtime = new DesktopRuntime(paths, provider))
        {
            var service = runtime.RemoteServices.WebUi;
            Assert.False(service.Enabled);
            Assert.True(service.Https);
            Assert.False(service.HasPassword);
            Assert.Equal(8686, service.Port);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetEnabledAsync(true));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetPortAsync(443));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetPasswordAsync("tiny"));
            var url = await StartAsync(service, https: true);
            using var client = new HttpClient(new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert?.GetCertHashString(HashAlgorithmName.SHA256) == service.Fingerprint?.Replace(":", "")
            });
            string html = await client.GetStringAsync(url, TestContext.Current.CancellationToken);
            Assert.Contains("/assets/main.js", html);
            var response = await client.PostAsJsonAsync(url + "api/login", new { password = Password }, TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode);
            string cookie = Assert.Single(response.Headers.GetValues("Set-Cookie")).ToLowerInvariant();
            Assert.Contains("secure", cookie);
            Assert.Contains("httponly", cookie);
            Assert.Contains("samesite=strict", cookie);
            string first = service.Fingerprint!;
            await service.RegenerateCertificateAsync();
            fingerprint = service.Fingerprint!;
            Assert.NotEqual(first, fingerprint);
            Assert.Contains("/assets/main.js", await client.GetStringAsync(url, TestContext.Current.CancellationToken));
        }
        await using var reopened = new DesktopRuntime(paths, provider);
        Assert.False(reopened.RemoteServices.WebUi.Enabled);
        Assert.True(reopened.RemoteServices.WebUi.HasPassword);
        await reopened.RemoteServices.WebUi.LoadCertificateAsync();
        Assert.Equal(fingerprint, reopened.RemoteServices.WebUi.Fingerprint);
    }

    [Fact]
    public async Task WebUiPlainHttpOnTheHttpsPortRedirectsToHttps()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var provider = new HttpClient(new FakeProvider());
        await using var runtime = new DesktopRuntime(paths, provider);
        var service = runtime.RemoteServices.WebUi;
        var url = await StartAsync(service, https: true);
        using var plain = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(url.Replace("https:", "http:")) };
        using var redirected = await plain.GetAsync("assets/main.js?v=1", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirected.StatusCode);
        Assert.Equal(url + "assets/main.js?v=1", redirected.Headers.Location?.ToString());
        Assert.Contains("no-store", redirected.Headers.CacheControl?.ToString());
        Assert.Empty(await redirected.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        using var named = new HttpRequestMessage(HttpMethod.Get, "/theme.css");
        named.Headers.Host = Environment.MachineName.ToLowerInvariant() + ":" + service.Port;
        using var namedRedirect = await plain.SendAsync(named, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, namedRedirect.StatusCode);
        Assert.Equal($"https://{Environment.MachineName.ToLowerInvariant()}:{service.Port}/theme.css", namedRedirect.Headers.Location?.ToString());
        using var otherPort = new HttpRequestMessage(HttpMethod.Get, "api/session");
        otherPort.Headers.Host = "example.invalid:1";
        Assert.Equal(HttpStatusCode.BadRequest, (await plain.SendAsync(otherPort, TestContext.Current.CancellationToken)).StatusCode);
        // The gate only exists while HTTPS is on; plain HTTP then serves the app directly.
        await service.SetHttpsAsync(false);
        var http = Assert.Single(service.Addresses);
        Assert.StartsWith("http://127.0.0.1:", http);
        using var serving = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        using var page = await serving.GetAsync(http, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Fact]
    public async Task WebUiEnabledSwitchSurvivesRestart()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var provider = new HttpClient(new FakeProvider());
        string url;
        await using (var runtime = new DesktopRuntime(paths, provider))
        {
            url = await StartAsync(runtime.RemoteServices.WebUi);
        }
        await using (var reopened = new DesktopRuntime(paths, provider))
        {
            Assert.False(reopened.RemoteServices.WebUi.Enabled);
            await reopened.RemoteServices.WebUi.RestoreAsync();
            Assert.True(reopened.RemoteServices.WebUi.Enabled);
            Assert.Equal(url, Assert.Single(reopened.RemoteServices.WebUi.Addresses));
            await reopened.RemoteServices.WebUi.SetEnabledAsync(false);
            Assert.False(reopened.RemoteServices.WebUi.Enabled);
        }
        await using var offAgain = new DesktopRuntime(paths, provider);
        await offAgain.RemoteServices.WebUi.RestoreAsync();
        Assert.False(offAgain.RemoteServices.WebUi.Enabled);
    }

    [Fact]
    public async Task WebUiEnforcesHostOriginSessionsAndPasswordRevocation()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var provider = new HttpClient(new FakeProvider());
        await using var runtime = new DesktopRuntime(paths, provider);
        var service = runtime.RemoteServices.WebUi;
        var cookies = new CookieContainer();
        var url = await StartAsync(service);
        using var browser = Browser(url, cookies);
        Assert.Contains("import", await browser.GetStringAsync("assets/main.js", TestContext.Current.CancellationToken));
        Assert.Contains("KaTeX", await browser.GetStringAsync("assets/vendor/katex/katex.min.js", TestContext.Current.CancellationToken));
        Assert.NotEmpty(await browser.GetByteArrayAsync("fonts/app", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("api/sync", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("local.json", TestContext.Current.CancellationToken)).StatusCode);
        using var offSite = new HttpRequestMessage(HttpMethod.Get, "api/session");
        offSite.Headers.Add("Origin", "https://example.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(offSite, TestContext.Current.CancellationToken)).StatusCode);
        using var rebinding = new HttpRequestMessage(HttpMethod.Get, "api/session");
        rebinding.Headers.Host = "example.invalid:" + service.Port;
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(rebinding, TestContext.Current.CancellationToken)).StatusCode);
        using var machineName = new HttpRequestMessage(HttpMethod.Get, "api/session");
        machineName.Headers.Host = Environment.MachineName.ToLowerInvariant() + ":" + service.Port;
        Assert.True((await browser.SendAsync(machineName, TestContext.Current.CancellationToken)).IsSuccessStatusCode);
        var wrong = await browser.PostAsJsonAsync("api/login", new { password = "wrong" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(9, (await wrong.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("attemptsLeft").GetInt32());
        (await browser.PostAsJsonAsync("api/login", new { password = Password }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        string session = Assert.Single(cookies.GetAllCookies().Cast<Cookie>()).Value;
        string stored = await File.ReadAllTextAsync(Path.Combine(paths.Root, "webui", "local.json"), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(session, stored);
        Assert.DoesNotContain(Password, stored);
        Assert.True((await browser.GetFromJsonAsync<JsonElement>("api/session", TestContext.Current.CancellationToken)).GetProperty("signedIn").GetBoolean());
        await service.SetPasswordAsync("different-fixture");
        Assert.False((await browser.GetFromJsonAsync<JsonElement>("api/session", TestContext.Current.CancellationToken)).GetProperty("signedIn").GetBoolean());
        (await browser.PostAsJsonAsync("api/login", new { password = "different-fixture" }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync("api/logout", new { }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        Assert.False((await browser.GetFromJsonAsync<JsonElement>("api/session", TestContext.Current.CancellationToken)).GetProperty("signedIn").GetBoolean());
        await service.SetEnabledAsync(false);
        Assert.Empty(service.Addresses);
    }

    [Fact]
    public async Task WebUiThemeRouteServesThePublishedPaletteWithoutCaching()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var provider = new HttpClient(new FakeProvider());
        await using var runtime = new DesktopRuntime(paths, provider);
        var cookies = new CookieContainer();
        var url = await StartAsync(runtime.RemoteServices.WebUi);
        using var browser = Browser(url, cookies);
        // Desktop overrides must also work before the shell publishes its palette.
        string fallback = await browser.GetStringAsync("theme.css", TestContext.Current.CancellationToken);
        Assert.StartsWith(".interaction-trust{display:none!important}", fallback);
        Assert.Contains(".title-canvas .title-content{padding-left:4px}", fallback);
        Assert.Contains(".code-header .code-copy{color:var(--md-primary)}", fallback);
        Assert.DoesNotContain(":root", fallback);
        runtime.PublishWebUiTheme("@font-face{font-family:\"AgoraApp\";src:url(\"/fonts/app\") format(\"truetype\");font-weight:100 900;font-display:swap}\n" +
            ":root{color-scheme:dark;--md-primary:#a1d39a;--app-font:\"AgoraApp\",system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif}\n");
        using var response = await browser.GetAsync("theme.css", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        string css = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("color-scheme:dark", css);
        Assert.Contains("--md-primary:#a1d39a", css);
        Assert.Contains(".interaction-trust{display:none!important}", css);
        Assert.Contains(".code-header .code-copy{color:var(--md-primary)}", css);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebUiAuthenticatedChatUsesDesktopModelsAndScopesBrowserAttachments(bool exerciseStop)
    {
        var handler = new FakeProvider(exerciseStop);
        using var provider = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), provider);
        runtime.SetProviderKey("OpenAI", SampleKey);
        runtime.SetFetchedModels("OpenAI", ["qwendemo"]);
        runtime.SetEnabledModels([new("OpenAI", "qwendemo")]);
        runtime.Settings.Update(root => { root["activeProvider"] = "OpenAI"; root["activeModel"] = "qwendemo"; });
        var cookies = new CookieContainer();
        var url = await StartAsync(runtime.RemoteServices.WebUi);
        using var browser = Browser(url, cookies);
        (await browser.PostAsJsonAsync("api/login", new { password = Password }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var socket = new ClientWebSocket();
        socket.Options.Cookies = cookies;
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Origin", url.TrimEnd('/'));
        await socket.ConnectAsync(new Uri(url.Replace("http:", "ws:") + "api/sync"), timeout.Token);
        Task Send(object value) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(),
            WebSocketMessageType.Text, true, timeout.Token).AsTask();
        async Task<JsonElement> Read(string type, Func<JsonElement, bool>? matches = null)
        {
            var data = new byte[512 * 1024];
            while (true)
            {
                int offset = 0;
                while (true)
                {
                    var result = await socket.ReceiveAsync(data.AsMemory(offset), timeout.Token);
                    Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                    offset += result.Count;
                    if (result.EndOfMessage) break;
                }
                string json = Encoding.UTF8.GetString(data, 0, offset);
                Assert.DoesNotContain(SampleKey, json);
                Assert.DoesNotContain(runtime.Paths.Root, json);
                var frame = JsonSerializer.Deserialize<JsonElement>(json);
                string? kind = frame.GetProperty("type").GetString();
                Assert.NotEqual("snackbar", kind);
                if (type == kind && (matches == null || matches(frame))) return frame;
            }
        }
        var connection = (await Read("connection")).GetProperty("connectionId").GetString();
        await Send(new { type = "open", seq = 0 });
        var composer = await Read("composer");
        Assert.Equal("OpenAI:qwendemo", composer.GetProperty("modelId").GetString());
        Assert.True(composer.GetProperty("modelValid").GetBoolean());
        if (exerciseStop)
        {
            await Send(new { type = "send", text = "first", seq = 0, actionId = 1 });
            var first = await Read("composer", frame => frame.GetProperty("stopRequestId").ValueKind == JsonValueKind.String);
            var chat = first.GetProperty("conversationId").GetString();
            var previous = first.GetProperty("stopRequestId").GetString();
            await Send(new { type = "stop", seq = 0 });
            await Read("composer", frame => !frame.GetProperty("generating").GetBoolean());

            await Send(new { type = "send", text = "next", seq = 0, actionId = 2 });
            var secondRun = await Read("composer", frame => frame.GetProperty("stopRequestId").ValueKind == JsonValueKind.String);
            var current = secondRun.GetProperty("stopRequestId").GetString();
            Assert.NotEqual(previous, current);
            await Send(new { type = "stop", seq = 0, conversationId = chat, requestId = previous, actionId = 999 });
            await Send(new { type = "stop", seq = 0, conversationId = "old chat", requestId = current, actionId = 999 });
            await Send(new { type = "stop", seq = 0, conversationId = chat, requestId = current, actionId = 3 });
            var stopped = await Read("composer", frame => !frame.GetProperty("generating").GetBoolean());
            Assert.Equal(3, stopped.GetProperty("actionId").GetInt64());
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            return;
        }
        var attachment = new ByteArrayContent("fixture text"u8.ToArray());
        attachment.Headers.ContentType = new("application/octet-stream");
        string path = $"api/attachments/{connection}?seq=0&uploadId=42&name=fixture.txt";
        using var other = Browser(url, new CookieContainer());
        (await other.PostAsJsonAsync("api/login", new { password = Password }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(path, attachment, TestContext.Current.CancellationToken)).StatusCode);
        (await browser.PostAsync(path, attachment, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        var ready = await Read("composer", frame => frame.GetProperty("attachments").EnumerateArray().Any(item =>
            item.GetProperty("state").GetString() == "READY"));
        var item = ready.GetProperty("attachments")[0];
        Assert.Equal($"web-{connection}-42", item.GetProperty("id").GetString());
        Assert.Equal("fixture text", item.GetProperty("text").GetString());
        await Send(new { type = "draft", text = "synthetic", revision = 1, seq = 0 });
        await Send(new { type = "send", text = "synthetic", seq = 0, actionId = 1 });
        var opened = await Read("opened", frame => frame.GetProperty("conversationId").ValueKind == JsonValueKind.String);
        var id = opened.GetProperty("conversationId").GetString()!;
        var answer = await Read("path", frame => frame.GetProperty("messages").EnumerateArray()
            .Any(row => row.GetProperty("participant").GetString() == "MODEL" && row.GetProperty("status").GetString() == "SUCCESS"));
        string? rowId = answer.GetProperty("messages")[1].GetProperty("id").GetString();
        await Send(new { type = "watch", messageIds = new[] { rowId } });
        var payload = (await Read("payload")).GetProperty("message");
        // Copy and edit consume the original source; rendered bodies live only in presentation.
        Assert.Contains("Synthetic **answer**", payload.GetProperty("text").GetProperty("markdown").GetString());
        Assert.Equal(0, payload.GetProperty("text").GetProperty("math").GetArrayLength());
        var presentation = payload.GetProperty("presentation");
        JsonElement rendered;
        if (presentation.GetProperty("useTimeline").GetBoolean())
        {
            Assert.Equal("answer", presentation.GetProperty("blocks")[0].GetProperty("type").GetString());
            rendered = presentation.GetProperty("blocks")[0].GetProperty("text");
        }
        else rendered = presentation.GetProperty("answer");
        Assert.Contains("Synthetic **answer**", rendered.GetProperty("markdown").GetString());
        Assert.Equal("x+1", rendered.GetProperty("math")[0].GetProperty("tex").GetString());
        Assert.NotNull(runtime.Store.ReadSnapshot(id));
        // No command is executed. Exercise only the desktop approval controller:
        // a guessed ID and an old challenge must never approve a later prompt.
        var gated = runtime.ShellConfirmation.ConfirmAsync(id, "Local Windows", "Synthetic prompt", timeout.Token);
        var interaction = await Read("interactions", frame => frame.GetProperty("items").GetArrayLength() == 1);
        string challenge = interaction.GetProperty("items")[0].GetProperty("id").GetString()!;
        Task Decide(long actionId, string requestId, bool enabled) => Send(new { type = "shell_decision", connectionId = connection,
            conversationId = id, seq = 0, actionId, requestId, enabled, alwaysAllow = true });
        await Decide(2, "1", true);
        await Read("interactions", frame => frame.GetProperty("actionId").GetInt64() == 2);
        Assert.False(gated.IsCompleted);
        await Decide(3, challenge, true);
        Assert.True(await gated);
        var second = runtime.ShellConfirmation.ConfirmAsync(id, "Local Windows", "Next prompt", timeout.Token);
        Assert.False(second.IsCompleted);
        await Decide(4, challenge, true);
        var next = await Read("interactions", frame => frame.GetProperty("actionId").GetInt64() == 4);
        Assert.False(second.IsCompleted);
        await Decide(5, next.GetProperty("items")[0].GetProperty("id").GetString()!, false);
        Assert.False(await second);
        await Send(new { type = "open", seq = 2 });
        await Send(new { type = "stop", seq = 2, conversationId = id, actionId = 999 });
        await Send(new { type = "send", text = "stale", seq = 0, actionId = 6 });
        await Send(new { type = "search", revision = 1, text = "Synthetic", connectionId = connection });
        Assert.Equal(id, (await Read("search", frame => !frame.GetProperty("searching").GetBoolean()))
            .GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(1, handler.Count);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(path, attachment, TestContext.Current.CancellationToken)).StatusCode);
        // Exercise the browser's own draft with a fake pair and no listener.
        var pair = new string('a', 64);
        runtime.Store.ConfigureNewChatSync(new(pair, "Android", true, false));
        var initial = await Read("composer", frame => frame.GetProperty("newChatSync").ValueKind == JsonValueKind.Object);
        Assert.False(initial.GetProperty("newChatSync").GetProperty("enabled").GetBoolean());
        await Send(new { type = "new_chat_sync", seq = 2, actionId = 7, enabled = true, device = "Android" });
        var selected = await Read("composer", frame => frame.GetProperty("actionId").GetInt64() == 7);
        Assert.True(selected.GetProperty("newChatSync").GetProperty("enabled").GetBoolean());
        Assert.Empty(runtime.Store.SharedSync(pair));
        await Send(new { type = "send", seq = 2, text = "second", actionId = 8, syncEnabled = true, syncDevice = "Android" });
        var shared = await Read("opened", frame => frame.GetProperty("conversationId").ValueKind == JsonValueKind.String);
        Assert.Equal(shared.GetProperty("conversationId").GetString(), Assert.Single(runtime.Store.SharedSync(pair)).Key);
        Assert.Null(runtime.Store.ActiveSyncRoot(pair, id));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
    }
}
