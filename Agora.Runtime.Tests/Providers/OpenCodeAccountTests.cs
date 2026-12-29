using System.Net;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenCodeAccountTests
{
    private const string Device = """
        {"device_code":"private-code","user_code":"ABCD-1234","verification_uri_complete":"/console/device?user_code=ABCD-1234","interval":5,"expires_in":600}
        """;
    private const string Session = """{"access_token":"test-access","refresh_token":"test-refresh","expires_in":3600,"org_id":"org-test"}""";
    private const string Provider = OpenCodeAccount.ProviderDisplayName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Script(params (int Status, string Json)[] replies) : HttpMessageHandler
    {
        public List<(string Endpoint, string Body, string? Authorization, string? Org)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            var response = replies[Requests.Count];
            Requests.Add((req.RequestUri!.AbsoluteUri,
                req.Content is null ? "" : await req.Content.ReadAsStringAsync(token),
                req.Headers.Authorization?.ToString(),
                req.Headers.TryGetValues("x-org-id", out var org) ? org.Single() : null));
            return new HttpResponseMessage((HttpStatusCode)response.Status) { Content = new StringContent(response.Json) };
        }
    }

    private static OpenCodeAccount Setup(HttpClient http, MemoryOAuthCredentialStore store) =>
        new(store, http, openBrowser: _ => { }, delay: (_, _) => Task.CompletedTask);

    [Fact]
    public async Task DeviceCodeStaysTransientAndRotationPersistsUntilRevocation()
    {
        using var script = new Script((200, Device), (400, """{"error":"authorization_pending"}"""),
            (200, """{"error":"slow_down"}"""), (200, Session),
            (200, """{"access_token":"rotated","refresh_token":"new-refresh","expires_in":3600}"""), (200, ""));
        using var http = new HttpClient(script);
        var store = new MemoryOAuthCredentialStore();
        string? browser = null;
        List<double> intervals = [];
        var account = new OpenCodeAccount(store, http, openBrowser: url => browser = url,
            delay: (interval, _) => { intervals.Add(interval.TotalSeconds); return Task.CompletedTask; });
        List<OAuthAccountState> events = [];
        account.StateChanged += events.Add;
        await account.SignInAsync(Ct);
        Assert.True(account.SignedIn);
        Assert.Contains(events, x => x.Busy && x.DeviceCode == "ABCD-1234");
        Assert.Null(account.State.DeviceCode);
        Assert.Equal("https://opencode.ai/console/device?client_id=agora&user_code=ABCD-1234", browser);
        Assert.Equal([5d, 5d, 10d], intervals);
        Assert.Equal("https://opencode.ai/console/auth/device/code", script.Requests[0].Endpoint);
        var start = JsonNode.Parse(script.Requests[0].Body)!;
        Assert.Equal("agora", start["client_id"]!.GetValue<string>());
        Assert.True(start["supports_org_scope"]!.GetValue<bool>());
        var poll = JsonNode.Parse(script.Requests[1].Body)!;
        Assert.Equal("https://opencode.ai/console/auth/device/token", script.Requests[1].Endpoint);
        Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", poll["grant_type"]!.GetValue<string>());
        Assert.Equal("private-code", poll["device_code"]!.GetValue<string>());
        Assert.DoesNotContain("private-code", store.Read());
        Assert.DoesNotContain("ABCD-1234", store.Read());
        var session = (IAccountSession)account;
        var login = session.Login!;
        Assert.True(await account.OnUnauthorizedAsync(Ct));
        Assert.Same(login, session.Login);
        Assert.Equal("Bearer rotated", (await session.HeadersAsync(login, Ct))["Authorization"]);
        var refresh = JsonNode.Parse(script.Requests[4].Body)!;
        Assert.Equal("test-refresh", refresh["refresh_token"]!.GetValue<string>());
        Assert.Equal("refresh_token", refresh["grant_type"]!.GetValue<string>());
        account = Setup(http, store);
        var headers = await account.HeadersAsync(Ct);
        Assert.Equal("Bearer rotated", headers["Authorization"]);
        Assert.Equal("org-test", headers["x-org-id"]);
        await account.SignOutAsync(Ct);
        Assert.Null(store.Read());
        Assert.False(account.State.SignedIn);
        Assert.Equal("https://opencode.ai/console/auth/oauth/revoke", script.Requests[5].Endpoint);
        Assert.Contains("token=new-refresh", script.Requests[5].Body);
        Assert.All(script.Requests, req => Assert.Null(req.Authorization));
    }

    [Theory]
    [InlineData("http://opencode.ai/console/device")]
    [InlineData("https://opencode.ai.example/console/device")]
    [InlineData("https://opencode.ai:8443/console/device")]
    [InlineData("/zen/login")]
    public async Task RejectsUnexpectedBrowserDestination(string path)
    {
        using var script = new Script((200, Device.Replace("/console/device", path)));
        using var http = new HttpClient(script);
        bool opened = false;
        var account = new OpenCodeAccount(new MemoryOAuthCredentialStore(), http, openBrowser: _ => opened = true);
        await account.SignInAsync(Ct);
        Assert.False(opened);
        Assert.False(account.State.SignedIn);
        Assert.NotNull(account.State.Error);
        Assert.Single(script.Requests);
    }

    [Fact]
    public async Task CancelBeforePollingClearsTheDisplayedCode()
    {
        using var script = new Script((200, Device));
        using var http = new HttpClient(script);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var store = new MemoryOAuthCredentialStore();
        var account = new OpenCodeAccount(store, http, openBrowser: _ => stop.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => account.SignInAsync(stop.Token));
        Assert.False(account.State.Busy);
        Assert.Null(account.State.DeviceCode);
        Assert.Null(store.Read());
        Assert.Single(script.Requests);
    }

    [Fact]
    public async Task TransientRefreshFailureKeepsCredentialsButInvalidGrantSignsOut()
    {
        using var script = new Script((200, Device), (200, Session.Replace("3600", "30")),
            (503, """{"error":"test-refresh"}"""), (400, """{"error":"invalid_grant"}"""));
        using var http = new HttpClient(script);
        var store = new MemoryOAuthCredentialStore();
        var account = Setup(http, store);
        await account.SignInAsync(Ct);
        var error = await Assert.ThrowsAsync<OAuthException>(() => account.GetAccessTokenAsync(Ct));
        Assert.DoesNotContain("test-refresh", error.Message);
        Assert.True(account.SignedIn);
        Assert.Null(await account.GetAccessTokenAsync(Ct));
        Assert.False(account.SignedIn);
        Assert.Null(store.Read());
        Assert.NotNull(account.State.Error);
    }

    [Fact]
    public async Task ReusedCredentialsAfterNewLoginRejectOldCatalogAndChatBindings()
    {
        using var script = new Script((200, Device), (200, Session), (200, ""), (200, Device), (200, Session));
        using var http = new HttpClient(script);
        var account = Setup(http, new MemoryOAuthCredentialStore());
        var session = (IAccountSession)account;
        await account.SignInAsync(Ct);
        var original = session.Login!;
        await account.SignOutAsync(Ct);
        await account.SignInAsync(Ct);
        Assert.NotSame(original, session.Login);
        Assert.False(await session.ReauthorizeAsync(original, Ct));
        await Assert.ThrowsAsync<OAuthException>(() => session.HeadersAsync(original, Ct));
        Assert.Equal("Bearer test-access", (await session.HeadersAsync(session.Login!, Ct))["Authorization"]);
        Assert.Equal(5, script.Requests.Count);
    }

    [Fact]
    public async Task GoCatalogAndChatRemainPinnedAndSendTheScopedTokenAndSession()
    {
        using var script = new Script((200, Device), (200, Session), (200, """
            {"data":[{"id":"m","type":"chat","limit":{"context":1000000}},
                     {"id":"e","type":"embedding"},{"id":"j","type":"decision"},{"id":"u"}]}
            """));
        using var http = new HttpClient(script);
        var account = Setup(http, new MemoryOAuthCredentialStore());
        await account.SignInAsync(Ct);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SetAccountsForTest(openCode: account);
        Assert.False(runtime.GetProvider("OpenCode Go")!.IsAccountProvider);
        runtime.SaveProvider(runtime.GetProvider(Provider)! with { BaseUrl = "https://opencode.ai/zen/v1" });
        var result = await runtime.SyncProviderModelsAsync(Provider, http, Ct);
        Assert.Null(result.Error);
        Assert.Equal(["m"], result.Models);
        Assert.Equal(1000000, result.Capacities!["m"].Context);
        Assert.Equal("https://opencode.ai/inference/go/v1/models", script.Requests[2].Endpoint);
        Assert.Equal("Bearer test-access", script.Requests[2].Authorization);
        Assert.Equal("org-test", script.Requests[2].Org);
        var model = new DesktopModelReference(Provider, "m");
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        var config = runtime.ActiveConfiguration!;
        var payload = JsonNode.Parse("""{"model":"m","stream":true,"messages":[{"role":"user","content":"test"}]}""")!.AsObject();
        var request = await OpenAiChatContext.FinalizeRequestAsync(config, payload, "conversation-id", Ct);
        using var message = request.CreateHttpRequest();
        Assert.Equal("https://opencode.ai/inference/go/v1/chat/completions", message.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer test-access", message.Headers.Authorization?.ToString());
        Assert.Equal("org-test", message.Headers.GetValues("x-org-id").Single());
        Assert.Equal("conversation-id", message.Headers.GetValues("x-opencode-session").Single());
        Assert.DoesNotContain("test-access", runtime.Settings.Read().Json);
        var other = config.WithConnection(new Uri("https://opencode.ai/zen/v1/chat/completions"),
            "m", null, _ => ValueTask.FromResult<string?>(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatContext.FinalizeRequestAsync(other, payload, "conversation-id", Ct));
    }
}
