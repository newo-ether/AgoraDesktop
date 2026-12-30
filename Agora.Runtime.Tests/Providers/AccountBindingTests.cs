using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AccountBindingTests
{
    private const string DeepSeek = DeepSeekAccount.ProviderDisplayName;
    private const string ChatGpt = ChatGptAccount.ProviderDisplayName;
    private const string OverrideUrl = "https://custom.example/v1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void SignIn(DesktopRuntime runtime, HttpClient http, string name = DeepSeek)
    {
        var credentials = new MemoryOAuthCredentialStore();
        if (name == DeepSeek)
        {
            credentials.Write("""{"token":"example-deepseek"}""");
            runtime.SetAccountsForTest(deepSeek: new DeepSeekAccount(credentials, http, "1.0.0", "https://platform.example"));
        }
        else
        {
            credentials.Write("""{"clientId":"id","accessToken":"example-openai","refreshToken":"refresh","expiresAt":4102444800000}""");
            runtime.SetAccountsForTest(chatGpt: new ChatGptAccount(credentials, http));
        }
    }

    private static OpenAiChatConfiguration Select(DesktopRuntime runtime, string name = DeepSeek)
    {
        var model = new DesktopModelReference(name, "m");
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        return runtime.ActiveConfiguration!;
    }

    [Theory]
    [InlineData(ChatGpt, "https://api.openai.com/v1", "/responses")]
    [InlineData(DeepSeek, "https://api.deepseek.com", "/chat/completions")]
    public async Task OAuthRequestsUseTheOfficialEndpointWithoutRewritingTheSavedUrl(string name, string url, string suffix)
    {
        using var handler = new Catalog();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SignIn(runtime, client, name);
        runtime.SaveProvider(runtime.GetProvider(name)! with { BaseUrl = OverrideUrl });
        var result = await runtime.SyncProviderModelsAsync(name, client, Ct);
        Assert.Null(result.Error);
        Assert.Equal(url + "/models", handler.Url);
        Assert.Equal(name == DeepSeek ? "example-deepseek" : "Bearer example-openai", handler.Auth);
        var selected = Select(runtime, name);
        using var chat = JsonDocument.Parse("""{"model":"m","stream":true,"messages":[{"role":"user","content":"test"}]}""");
        var payload = JsonNode.Parse(selected.CompilePayload(chat.RootElement).GetRawText())!.AsObject();
        var request = await OpenAiChatContext.FinalizeRequestAsync(selected, payload, "example", Ct);
        using var message = request.CreateHttpRequest();
        Assert.Equal(url + suffix, message.RequestUri!.AbsoluteUri);
        Assert.Equal(handler.Auth, Catalog.Credential(message));
        Assert.Equal(OverrideUrl, runtime.GetProvider(name)!.BaseUrl);
        var changed = selected.WithConnection(new Uri(url + "/other"), "m", null, _ => ValueTask.FromResult<string?>(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatContext.FinalizeRequestAsync(changed, payload, "example", Ct));
    }

    [Fact]
    public async Task CustomProviderWithAnAccountNameKeepsItsOwnEndpointAndCredential()
    {
        using var handler = new Catalog();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SignIn(runtime, client);
        runtime.DeleteProvider(DeepSeek);
        runtime.SaveProviderDraft(null, new(DeepSeek, ProviderProtocol.OpenAiChat, OverrideUrl, false, []),
            [new("id", "Primary", "example-custom")], "id");
        Assert.Null((await runtime.SyncProviderModelsAsync(DeepSeek, client, Ct)).Error);
        Assert.Equal(OverrideUrl + "/models", handler.Url);
        Assert.Equal("Bearer example-custom", handler.Auth);
        var selected = Select(runtime);
        Assert.Null(selected.AccountTransport);
        Assert.Equal(OverrideUrl + "/chat/completions", selected.Endpoint.AbsoluteUri);
        Assert.Equal("example-custom", selected.BearerToken);
    }

    [Fact]
    public async Task EditingAnActiveAccountPublishesAnAuthorizedTransportOnItsNextRevisionOnly()
    {
        using var client = new HttpClient(new Catalog());
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SignIn(runtime, client);
        runtime.SetFetchedModels(DeepSeek, ["m"]);
        var original = Select(runtime).AccountTransport!;
        runtime.SaveProvider(runtime.GetProvider(DeepSeek)! with { BaseUrl = OverrideUrl });
        await Assert.ThrowsAsync<OAuthException>(() => original.ResolveHeadersAsync(Ct));
        var current = Assert.IsType<OpenAiChatConfiguration>(runtime.ActiveConfiguration);
        Assert.Equal("api.deepseek.com", current.Endpoint.Host);
        Assert.Equal("example-deepseek", (await current.AccountTransport!.ResolveHeadersAsync(Ct))[DeepSeekAccount.TokenHeader]);
    }

    [Fact]
    public async Task RefreshKeepsTheSameConnectionButRecreationAndExitRevokeOldHandles()
    {
        using var client = new HttpClient(new Catalog());
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SignIn(runtime, client);
        runtime.SetFetchedModels(DeepSeek, ["m"]);
        var original = Select(runtime).AccountTransport!;
        runtime.SetFetchedModels(DeepSeek, ["m", "n"]);
        Assert.Equal("example-deepseek", (await original.ResolveHeadersAsync(Ct))[DeepSeekAccount.TokenHeader]);
        runtime.DeleteProvider(DeepSeek);
        runtime.EnsureBuiltInProviderListed(DeepSeek);
        runtime.SetFetchedModels(DeepSeek, ["m"]);
        var current = Select(runtime).AccountTransport!;
        Assert.False(await original.ReauthorizeAsync(Ct));
        await Assert.ThrowsAsync<OAuthException>(() => original.ResolveHeadersAsync(Ct));
        Assert.Equal("example-deepseek", (await current.ResolveHeadersAsync(Ct))[DeepSeekAccount.TokenHeader]);
        await runtime.DisposeAsync();
        Assert.Null(runtime.ActiveConfiguration);
        Assert.False(await current.ReauthorizeAsync(Ct));
        await Assert.ThrowsAsync<OAuthException>(() => current.ResolveHeadersAsync(Ct));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task DelayedResponseCannotOverwriteCatalogOrReauthorizeAfterExit(HttpStatusCode status)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Catalog(status, release.Task);
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SignIn(runtime, client);
        runtime.SetFetchedModels(DeepSeek, ["original"]);
        var pending = runtime.SyncProviderModelsAsync(DeepSeek, client, Ct);
        try
        {
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await runtime.DisposeAsync();
        }
        finally { release.TrySetResult(); }
        Assert.Null((await pending).Models);
        Assert.Equal(["original"], runtime.ReadFetchedModels()[DeepSeek]);
        Assert.True(runtime.GetAccount(DeepSeek)!.SignedIn);
        Assert.Null((await runtime.SyncProviderModelsAsync(DeepSeek, client, Ct)).Models);
        Assert.Equal(1, handler.Requests);
    }

    private sealed class Catalog(HttpStatusCode status = HttpStatusCode.OK, Task? release = null) : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Url { get; private set; }
        public string? Auth { get; private set; }
        public int Requests { get; private set; }

        internal static string? Credential(HttpRequestMessage message) =>
            message.Headers.TryGetValues(DeepSeekAccount.TokenHeader, out var values)
                ? values.Single() : message.Headers.Authorization?.ToString();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Url = request.RequestUri!.AbsoluteUri;
            Auth = Credential(request);
            Started.TrySetResult();
            if (release != null) await release.WaitAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"data":[{"id":"m"}],"models":[{"id":"m"}]}""")
            };
        }
    }
}
