using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AccountProviderTests
{
    // ---------------------------------------------------------------- ChatGptResponsesAdapter

    [Theory]
    [InlineData("gpt-6.2", true)]
    [InlineData("gpt-6.2-mini", true)]
    [InlineData("gpt-7", true)]
    [InlineData("gpt-6.1", false)]
    [InlineData("gpt-5.4", false)]
    [InlineData("o3", false)]
    [InlineData("", false)]
    public void ChatGptAdapterDetectsInstructionSuffixModels(string model, bool expected)
    {
        Assert.Equal(expected, ChatGptResponsesAdapter.UsesInstructionSuffix(model));
    }

    [Fact]
    public void ChatGptAdapterTransformsGpt62BodyWithDeveloperRoleNamespaceAndPriorityTier()
    {
        var body = new JsonObject
        {
            ["model"] = "gpt-6.2",
            ["service_tier"] = "fast",
            ["input"] = new JsonArray
            {
                new JsonObject { ["id"] = "sys_1", ["role"] = "system", ["content"] = "Be terse." },
                new JsonObject { ["id"] = "msg_1", ["role"] = "user", ["content"] = "Hi" },
                new JsonObject { ["id"] = "rs_drop", ["type"] = "reasoning", ["summary"] = new JsonArray() },
                new JsonObject { ["id"] = "rs_keep", ["type"] = "reasoning", ["encrypted_content"] = "enc_blob" },
                new JsonObject { ["id"] = "fc_1", ["type"] = "function_call", ["name"] = "calc", ["call_id"] = "c1", ["arguments"] = "{}" },
                new JsonObject { ["id"] = "ws_1", ["type"] = "web_search_call" },
                new JsonObject { ["type"] = "web_search_call" }
            },
            ["tools"] = new JsonArray
            {
                new JsonObject { ["type"] = "function", ["name"] = "calc", ["parameters"] = new JsonObject() },
                new JsonObject { ["type"] = "web_search" }
            }
        };

        ChatGptResponsesAdapter.Transform(body);

        Assert.False(body.ContainsKey("instructions"));
        Assert.Equal("priority", body["service_tier"]?.GetValue<string>());
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.True(body["stream"]!.GetValue<bool>());

        var input = body["input"]!.AsArray();
        Assert.Equal(5, input.Count);
        Assert.Equal("developer", input[0]!.AsObject()["role"]?.GetValue<string>());
        Assert.False(input[0]!.AsObject().ContainsKey("id"));
        Assert.Equal("user", input[1]!.AsObject()["role"]?.GetValue<string>());
        Assert.Equal("reasoning", input[2]!.AsObject()["type"]?.GetValue<string>());
        Assert.Equal("enc_blob", input[2]!.AsObject()["encrypted_content"]?.GetValue<string>());
        Assert.False(input[2]!.AsObject().ContainsKey("id"));
        Assert.Equal("agora", input[3]!.AsObject()["namespace"]?.GetValue<string>());
        Assert.False(input[3]!.AsObject().ContainsKey("id"));
        Assert.Equal("ws_1", input[4]!.AsObject()["id"]?.GetValue<string>());

        var tools = body["tools"]!.AsArray();
        Assert.Equal(2, tools.Count);
        var ns = tools[0]!.AsObject();
        Assert.Equal("namespace", ns["type"]?.GetValue<string>());
        Assert.Equal("agora", ns["name"]?.GetValue<string>());
        Assert.Single(ns["tools"]!.AsArray());
        Assert.Equal("web_search", tools[1]!.AsObject()["type"]?.GetValue<string>());
    }

    [Fact]
    public void ChatGptAdapterLiftsSystemMessagesToInstructionsForPreGpt62()
    {
        var body = new JsonObject
        {
            ["model"] = "gpt-5.4",
            ["input"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = "System A" },
                new JsonObject { ["role"] = "user", ["content"] = "Hello" }
            }
        };

        ChatGptResponsesAdapter.Transform(body);

        Assert.Equal("System A", body["instructions"]?.GetValue<string>());
        var input = body["input"]!.AsArray();
        Assert.Single(input);
        Assert.Equal("user", input[0]!.AsObject()["role"]?.GetValue<string>());
    }

    [Fact]
    public void ChatGptAdapterParsesAndFiltersVisibleModels()
    {
        var root = JsonNode.Parse("""
        {
          "models": [
            { "slug": "gpt-6.2", "visibility": "list" },
            { "slug": "gpt-hidden", "visibility": "hide" },
            { "slug": "gpt-6.2", "visibility": "list" },
            { "id": "gpt-5.4" }
          ]
        }
        """)!.AsObject();

        var models = ChatGptResponsesAdapter.ParseModels(root);
        Assert.Equal(["gpt-6.2", "gpt-5.4"], models);
    }

    [Fact]
    public void ResponsesRequestValidationAllowsStatelessEncryptedReasoningWithoutId()
    {
        using var validDoc = JsonDocument.Parse("""
        {
          "model": "gpt-6.2",
          "stream": true,
          "input": [
            { "type": "reasoning", "encrypted_content": "opaque" }
          ]
        }
        """);
        OpenAiResponsesRequest.Validate(validDoc.RootElement);

        using var invalidDoc = JsonDocument.Parse("""
        {
          "model": "gpt-6.2",
          "stream": true,
          "input": [
            { "type": "reasoning" }
          ]
        }
        """);
        Assert.Throws<ArgumentException>(() => OpenAiResponsesRequest.Validate(invalidDoc.RootElement));
    }

    // ---------------------------------------------------------------- OpenAiIdToken RS256 & JWKS refresh

    [Fact]
    public async Task OpenAiIdTokenVerifiesRs256RefreshesJwksAndRejectsInvalidClaims()
    {
        using var rsaOld = RSA.Create(2048);
        using var rsaNew = RSA.Create(2048);
        int jwksCalls = 0;

        using var handler = new DelegateHttpHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/openid-configuration")
            {
                return JsonResponse(new JsonObject
                {
                    ["issuer"] = "https://auth.test",
                    ["jwks_uri"] = "https://auth.test/jwks"
                });
            }
            if (path == "/jwks")
            {
                jwksCalls++;
                var key = jwksCalls == 1 ? ExportRsaJwk(rsaOld, "k-old") : ExportRsaJwk(rsaNew, "k-new");
                return JsonResponse(new JsonObject { ["keys"] = new JsonArray { key } });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var oidc = new OpenAiOidc("https://auth.test");
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long exp = (nowMs / 1000L) + 3600;

        // First call caches k-old; token signed with k-new triggers one JWKS refresh and succeeds.
        string validToken = SignIdToken(rsaNew, "k-new", "https://auth.test", "cid-1", "nonce-1", "sub-1", "alice@example.com", "plus", exp);
        var identity = await OpenAiIdToken.VerifyAsync(validToken, "cid-1", "nonce-1", nowMs, oidc, http, TestContext.Current.CancellationToken);
        Assert.Equal("sub-1", identity.Subject);
        Assert.Equal("alice@example.com", identity.Email);
        Assert.Equal("plus", identity.Plan);
        Assert.Equal(2, jwksCalls);

        // Wrong nonce fails.
        await Assert.ThrowsAsync<OAuthException>(() =>
            OpenAiIdToken.VerifyAsync(validToken, "cid-1", "wrong-nonce", nowMs, oidc, http, TestContext.Current.CancellationToken));

        // Expired token fails.
        string expiredToken = SignIdToken(rsaNew, "k-new", "https://auth.test", "cid-1", "nonce-1", "sub-1", null, null, (nowMs / 1000L) - 600);
        await Assert.ThrowsAsync<OAuthException>(() =>
            OpenAiIdToken.VerifyAsync(expiredToken, "cid-1", "nonce-1", nowMs, oidc, http, TestContext.Current.CancellationToken));
    }

    // ---------------------------------------------------------------- ChatGptAccount loopback SIWC

    [Fact]
    public async Task ChatGptAccountSignInRestartsOnInvalidGrantRotatesRefreshAndRevokesOnSignOut()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "k1");
        int tokenExchanges = 0;
        bool revoked = false;
        var seenRefreshTokens = new List<string>();
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var store = new MemoryOAuthCredentialStore();
        using var callbackClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        using var apiHandler = new DelegateHttpHandler(async (request, ct) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/openid-configuration")
            {
                return JsonResponse(new JsonObject
                {
                    ["issuer"] = "https://auth.test",
                    ["jwks_uri"] = "https://auth.test/jwks",
                    ["token_endpoint"] = "https://auth.test/oauth/token",
                    ["revocation_endpoint"] = "https://auth.test/oauth/revoke"
                });
            }
            if (path == "/jwks")
                return JsonResponse(new JsonObject { ["keys"] = new JsonArray { jwk } });
            if (path == "/oauth/revoke")
            {
                revoked = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path == "/api/accounts/oauth/token")
            {
                string formText = await request.Content!.ReadAsStringAsync(ct);
                var form = ParseForm(formText);
                if (form["grant_type"] == "authorization_code")
                {
                    tokenExchanges++;
                    if (tokenExchanges == 1)
                    {
                        return JsonResponse(new JsonObject
                        {
                            ["error"] = "invalid_grant",
                            ["error_description"] = "expired code"
                        }, HttpStatusCode.BadRequest);
                    }
                    long exp = clock.GetUtcNow().ToUnixTimeSeconds() + 3600;
                    string idToken = SignIdToken(rsa, "k1", "https://auth.test", form["client_id"], form["code"].Split(':')[1], "sub-42", "newo@example.com", "pro", exp);
                    return JsonResponse(new JsonObject
                    {
                        ["access_token"] = "access-1",
                        ["refresh_token"] = "refresh-1",
                        ["id_token"] = idToken,
                        ["expires_in"] = 3600,
                        ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct"
                    });
                }
                if (form["grant_type"] == "refresh_token")
                {
                    string rt = form["refresh_token"];
                    seenRefreshTokens.Add(rt);
                    if (rt == "refresh-1")
                    {
                        return JsonResponse(new JsonObject
                        {
                            ["access_token"] = "access-2",
                            ["refresh_token"] = "refresh-2",
                            ["expires_in"] = 3600
                        });
                    }
                    return JsonResponse(new JsonObject
                    {
                        ["error"] = "invalid_grant",
                        ["error_description"] = "refresh revoked"
                    }, HttpStatusCode.BadRequest);
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(apiHandler);
        var oidc = new OpenAiOidc("https://auth.test");

        void SimulateBrowser(string authorizeUrl)
        {
            _ = Task.Run(async () =>
            {
                string nextUrl = authorizeUrl;
                for (int hop = 0; hop < 3; hop++)
                {
                    var query = ParseQuery(new Uri(nextUrl).Query);
                    string redirectUri = query["redirect_uri"];
                    string state = query["state"];
                    string nonce = query["nonce"];
                    string clientId = query["client_id"] == "dynamic_agent_client" ? "issued-client-9" : query["client_id"];
                    string callback = $"{redirectUri}?code=code{hop}:{Uri.EscapeDataString(nonce)}&state={Uri.EscapeDataString(state)}&client_id={Uri.EscapeDataString(clientId)}";
                    using var reply = await callbackClient.GetAsync(callback);
                    if (reply.StatusCode == HttpStatusCode.Found && reply.Headers.Location is { } loc)
                    {
                        nextUrl = loc.ToString();
                        continue;
                    }
                    break;
                }
            });
        }

        var account = new ChatGptAccount(store, http, clock, oidc, SimulateBrowser, preferredPort: 0, signInTimeout: TimeSpan.FromSeconds(15));
        await account.SignInAsync(TestContext.Current.CancellationToken);

        Assert.True(account.SignedIn);
        Assert.Equal(2, tokenExchanges);
        Assert.Equal("newo@example.com", account.State.Account);
        Assert.Equal("Pro", Assert.Single(account.State.Details).Value);
        Assert.Equal("access-1", await account.GetAccessTokenAsync(TestContext.Current.CancellationToken));

        var session = (IAccountSession)account;
        var original = session.Login!;
        // Advance near expiry -> rotates refresh-1 -> access-2 / refresh-2.
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal("access-2", await account.GetAccessTokenAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["refresh-1"], seenRefreshTokens);
        Assert.Same(original, session.Login);
        Assert.Equal("Bearer access-2", (await session.HeadersAsync(original, TestContext.Current.CancellationToken))["Authorization"]);

        // Unauthorized after refresh-2 is revoked -> ends session cleanly.
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.False(await account.OnUnauthorizedAsync(TestContext.Current.CancellationToken));
        Assert.False(account.SignedIn);
        Assert.NotNull(account.State.Error);

        // Re-sign in and sign out -> hits revocation endpoint.
        tokenExchanges = 1; // skip invalid_grant on second sign-in
        await account.SignInAsync(TestContext.Current.CancellationToken);
        Assert.True(account.SignedIn);
        Assert.NotSame(original, session.Login);
        Assert.False(await session.ReauthorizeAsync(original, TestContext.Current.CancellationToken));
        Assert.True(account.SignedIn);
        await account.SignOutAsync(TestContext.Current.CancellationToken);
        Assert.False(account.SignedIn);
        Assert.True(revoked);
    }

    // ---------------------------------------------------------------- DeepSeekAccount loopback DSH

    [Fact]
    public async Task DeepSeekAccountSignInBalancesAndSessionEndOn40003()
    {
        var store = new MemoryOAuthCredentialStore();
        using var callbackClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        string? capturedState = null;
        string? capturedRedirect = null;
        bool logoutCalled = false;
        int summaryCalls = 0;
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var apiHandler = new DelegateHttpHandler(async (request, ct) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/auth-api/v0/dsh/auth_init")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                capturedState = body["state"]!.GetValue<string>();
                capturedRedirect = body["redirect_uri"]!.GetValue<string>();
                return JsonResponse(new JsonObject
                {
                    ["code"] = 0,
                    ["data"] = new JsonObject
                    {
                        ["biz_code"] = 0,
                        ["biz_data"] = new JsonObject
                        {
                            ["authorize_url"] = "https://platform.test/dsh/authorize?id=1",
                            ["authorize_id"] = "aid-1",
                            ["expires_in"] = 120
                        }
                    }
                });
            }
            if (path == "/auth-api/v0/dsh/auth_exchange")
            {
                return JsonResponse(new JsonObject
                {
                    ["code"] = 0,
                    ["data"] = new JsonObject
                    {
                        ["biz_code"] = 0,
                        ["biz_data"] = new JsonObject
                        {
                            ["token"] = "dsh-token-xyz",
                            ["authorized_url"] = "https://platform.test/dsh/authorized?ok=1",
                            ["user"] = new JsonObject { ["email"] = "ds@example.com" }
                        }
                    }
                });
            }
            if (path == "/api/v0/users/get_user_summary")
            {
                Assert.True(request.Headers.TryGetValues(DeepSeekAccount.TokenHeader, out var values));
                Assert.Equal("dsh-token-xyz", Assert.Single(values));
                int call = Interlocked.Increment(ref summaryCalls);
                if (call is 2 or 3)
                {
                    if (call == 3) delayed.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
                if (call is 1 or 2)
                {
                    return JsonResponse(new JsonObject
                    {
                        ["code"] = 0,
                        ["data"] = new JsonObject
                        {
                            ["biz_code"] = 0,
                            ["biz_data"] = new JsonObject
                            {
                                ["normal_wallets"] = new JsonArray
                                {
                                    new JsonObject { ["currency"] = "CNY", ["balance"] = "10.129" },
                                    new JsonObject { ["currency"] = "CNY", ["balance"] = "5.00" },
                                    new JsonObject { ["currency"] = "USD", ["balance"] = "2.50" },
                                    new JsonObject { ["currency"] = "USD", ["balance"] = "0E-16" }
                                },
                                ["bonus_wallets"] = new JsonArray
                                {
                                    new JsonObject { ["currency"] = "CNY", ["balance"] = "3.45" }
                                }
                            }
                        }
                    });
                }
                return JsonResponse(new JsonObject { ["code"] = 40003, ["msg"] = "expired" });
            }
            if (path == "/auth-api/v0/users/logout")
            {
                logoutCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(apiHandler);
        var account = new DeepSeekAccount(store, http, "1.0.0", "https://platform.test", _url =>
        {
            _ = Task.Run(async () =>
            {
                string callback = $"{capturedRedirect}?code=dsh-code&state={Uri.EscapeDataString(capturedState!)}";
                using var reply = await callbackClient.GetAsync(callback);
                Assert.Equal(HttpStatusCode.Found, reply.StatusCode);
                Assert.Contains("login_source=web", reply.Headers.Location!.ToString());
            });
        }, preferredPort: 0);

        await account.SignInAsync(TestContext.Current.CancellationToken);
        Assert.True(account.SignedIn);
        Assert.Equal("ds@example.com", account.State.Account);
        Assert.Equal("dsh-token-xyz", await account.GetAccessTokenAsync(TestContext.Current.CancellationToken));

        await account.RefreshDetailsAsync(TestContext.Current.CancellationToken);
        Assert.Equal("¥15.12 · $2.50", account.State.Details.Single(d => d.Kind == AccountDetailKind.Balance).Value);
        Assert.Equal("¥3.45", account.State.Details.Single(d => d.Kind == AccountDetailKind.BonusBalance).Value);

        var session = (IAccountSession)account;
        var original = session.Login!;
        // Hold a successful balance and a session-ended response until the same token is reused.
        var balance = account.RefreshDetailsAsync(TestContext.Current.CancellationToken);
        var expired = account.RefreshDetailsAsync(TestContext.Current.CancellationToken);
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Code 40003 ends session.
        await account.RefreshDetailsAsync(TestContext.Current.CancellationToken);
        Assert.False(account.SignedIn);
        Assert.NotNull(account.State.Error);

        // Re-sign in and sign out calls logout.
        await account.SignInAsync(TestContext.Current.CancellationToken);
        release.TrySetResult();
        await Task.WhenAll(balance, expired);
        Assert.Empty(account.State.Details);
        Assert.Null(account.State.Error);
        Assert.True(account.SignedIn);
        Assert.NotSame(original, session.Login);
        Assert.False(await session.ReauthorizeAsync(original, TestContext.Current.CancellationToken));
        Assert.True(account.SignedIn);
        await account.SignOutAsync(TestContext.Current.CancellationToken);
        Assert.False(account.SignedIn);
        Assert.True(logoutCalled);
    }

    // ---------------------------------------------------------------- Protected credential store

    [Fact]
    public void ProtectedOAuthCredentialStoreRoundTripsLargePayloadAndDeletes()
    {
        var paths = DesktopRuntimeTests.Paths();
        var store = new ProtectedOAuthCredentialStore(paths.Root, "test-account", ExecutionPlatform.Current.Protection(false));
        string payload = "{\"token\":\"" + new string('A', 4096) + "\"}";

        store.Write(payload);
        string filePath = Path.Combine(paths.Root, "oauth", "test-account.dat");
        Assert.True(File.Exists(filePath));
        Assert.NotEqual(payload, Encoding.UTF8.GetString(File.ReadAllBytes(filePath)));
        Assert.Equal(payload, store.Read());

        store.Delete();
        Assert.Null(store.Read());
        Assert.False(File.Exists(filePath));
    }

    // ---------------------------------------------------------------- OpenAiChatClient retry & reauthorize

    [Fact]
    public async Task ChatClientDoesNotRetry429WhenRetryRateLimitIsFalse()
    {
        int attempts = 0;
        using var handler = new DelegateHttpHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("rate limited") };
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        using var body = JsonDocument.Parse("""{"model":"gpt-6.2","stream":true,"input":[{"role":"user","content":"hi"}]}""");
        var request = new OpenAiChatRequest(new Uri("https://api.test/v1/responses"), body.RootElement, bearerToken: "tok", responsesApi: true)
        {
            RetryRateLimit = false
        };

        var events = new List<ProviderStreamEvent>();
        await foreach (var ev in client.StreamWithRetryAsync(_ => Task.FromResult(request), TestContext.Current.CancellationToken))
            events.Add(ev);

        Assert.Equal(1, attempts);
        var failed = Assert.Single(events.OfType<ProviderStreamEvent.Failed>());
        Assert.Equal(429, failed.Failure.HttpStatus);
    }

    [Fact]
    public async Task ChatClientReauthorizesOnceOn401BeforeYielding()
    {
        int attempts = 0;
        int reauthCalls = 0;
        string currentToken = "old-tok";
        var seenAuth = new List<string?>();
        using var handler = new DelegateHttpHandler(req =>
        {
            attempts++;
            seenAuth.Add(req.Headers.Authorization?.ToString());
            if (attempts == 1)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("expired") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiChatClient(http) { RetryWait = (_, _) => Task.CompletedTask };
        using var body = JsonDocument.Parse("""{"model":"deepseek-chat","stream":true,"messages":[{"role":"user","content":"hi"}]}""");
        var chunks = new List<string>();

        await foreach (var ev in client.StreamWithRetryAsync(
            _ => Task.FromResult(new OpenAiChatRequest(new Uri("https://api.test/v1/chat/completions"), body.RootElement, bearerToken: currentToken)),
            TestContext.Current.CancellationToken,
            reauthorize: _ =>
            {
                reauthCalls++;
                currentToken = "new-tok";
                return Task.FromResult(true);
            }))
        {
            if (ev is ProviderStreamEvent.TextDelta delta) chunks.Add(delta.Text);
        }

        Assert.Equal(2, attempts);
        Assert.Equal(1, reauthCalls);
        Assert.Equal(["Bearer old-tok", "Bearer new-tok"], seenAuth);
        Assert.Equal(["ok"], chunks);
    }

    // ---------------------------------------------------------------- DesktopRuntime account model sync & status

    [Fact]
    public async Task RuntimeSyncsDeepSeekAccountModelsWithDshTokenAndReportsStatus()
    {
        var paths = DesktopRuntimeTests.Paths();
        var dsStore = new MemoryOAuthCredentialStore();
        dsStore.Write("{\"deviceId\":\"dev-1\",\"token\":\"dsh-live\",\"account\":\"dev@deepseek.test\"}");
        using var unusedHttp = new HttpClient(new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var dsAccount = new DeepSeekAccount(dsStore, unusedHttp, "1.0.0", "https://platform.test");

        await using var runtime = new DesktopRuntime(paths);
        runtime.SetAccountsForTest(deepSeek: dsAccount);

        var dsProvider = runtime.GetProvider(DeepSeekAccount.ProviderDisplayName)!;
        var status = runtime.ProviderStatus(dsProvider);
        Assert.True(status.Configured);
        Assert.Equal(ProviderState.SignedIn, status.State);
        Assert.Equal("dev@deepseek.test", status.Detail);

        string? sentToken = null;
        using var syncClient = new HttpClient(new DelegateHttpHandler(req =>
        {
            if (req.Headers.TryGetValues(DeepSeekAccount.TokenHeader, out var values))
                sentToken = values.FirstOrDefault();
            return JsonResponse(new JsonObject
            {
                ["data"] = new JsonArray
                {
                    new JsonObject { ["id"] = "deepseek-reasoner" },
                    new JsonObject { ["id"] = "deepseek-chat" }
                }
            });
        }));

        var result = await runtime.SyncProviderModelsAsync(DeepSeekAccount.ProviderDisplayName, syncClient, TestContext.Current.CancellationToken);
        Assert.Null(result.Error);
        Assert.Equal("dsh-live", sentToken);
        Assert.Equal(["deepseek-chat", "deepseek-reasoner"], result.Models);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task PendingCatalogAndChatCannotUseTheReplacementLogin(HttpStatusCode status)
    {
        const string provider = DeepSeekAccount.ProviderDisplayName;
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        DeepSeekAccount SignedIn(string token)
        {
            var store = new MemoryOAuthCredentialStore();
            store.Write(new JsonObject { ["token"] = token }.ToJsonString());
            return new DeepSeekAccount(store, http, "1.0.0", "https://platform.test");
        }

        var first = SignedIn("first");
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SetAccountsForTest(deepSeek: first);
        var model = new DesktopModelReference(provider, "kept");
        runtime.SetFetchedModels(provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        var previous = runtime.ActiveConfiguration!.AccountTransport!;
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new DelegateHttpHandler(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            pending.TrySetResult(request.Headers.GetValues(DeepSeekAccount.TokenHeader).Single());
            await release.Task.WaitAsync(token);
            return new HttpResponseMessage(status) { Content = new StringContent("""{"data":[{"id":"stale"}]}""") };
        }));

        var sync = runtime.SyncProviderModelsAsync(provider, client, ct);
        var second = SignedIn("second");
        try
        {
            Assert.Equal("first", await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            await first.SignOutAsync(ct);
            runtime.SetAccountsForTest(deepSeek: second);
        }
        finally { release.TrySetResult(); }

        var outcome = await sync;
        Assert.Null(outcome.Models);
        Assert.NotNull(outcome.Error);
        Assert.Equal(1, calls);
        Assert.True(second.SignedIn);
        Assert.Equal(["kept"], runtime.ReadFetchedModels()[provider]);
        Assert.Contains(model, runtime.ReadEnabledModels());
        Assert.False(await previous.ReauthorizeAsync(ct));
        await Assert.ThrowsAsync<OAuthException>(() => previous.ResolveHeadersAsync(ct));
        var current = await runtime.ActiveConfiguration!.AccountTransport!.ResolveHeadersAsync(ct);
        Assert.Equal("second", current[DeepSeekAccount.TokenHeader]);
    }

    // ---------------------------------------------------------------- helpers

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle;
        public DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> sync) =>
            handle = (req, _) => Task.FromResult(sync(req));
        public DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncHandler) =>
            handle = asyncHandler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, cancellationToken);
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    private static HttpResponseMessage JsonResponse(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static JsonObject ExportRsaJwk(RSA rsa, string kid)
    {
        var p = rsa.ExportParameters(false);
        return new JsonObject
        {
            ["kty"] = "RSA",
            ["kid"] = kid,
            ["n"] = Pkce.Base64UrlEncode(p.Modulus!),
            ["e"] = Pkce.Base64UrlEncode(p.Exponent!)
        };
    }

    private static string SignIdToken(RSA rsa, string kid, string issuer, string audience, string nonce,
        string subject, string? email, string? plan, long exp)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["kid"] = kid, ["typ"] = "JWT" };
        var payload = new JsonObject
        {
            ["iss"] = issuer,
            ["aud"] = audience,
            ["nonce"] = nonce,
            ["sub"] = subject,
            ["exp"] = exp
        };
        if (email is not null) payload["email"] = email;
        if (plan is not null) payload["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_plan_type"] = plan };
        string h = Pkce.Base64UrlEncode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        string p = Pkce.Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        byte[] sig = rsa.SignData(Encoding.ASCII.GetBytes(h + "." + p), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return h + "." + p + "." + Pkce.Base64UrlEncode(sig);
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        ParseForm(query.TrimStart('?'));

    private static Dictionary<string, string> ParseForm(string form)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in form.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq < 0) result[Uri.UnescapeDataString(part.Replace('+', ' '))] = "";
            else result[Uri.UnescapeDataString(part[..eq].Replace('+', ' '))] = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return result;
    }
}
