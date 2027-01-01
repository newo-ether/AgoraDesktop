using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Agora.Execution;

/// <summary>
/// Persisted SIWC record. HostId and ClientId outlive sign-out: the host id stays stable for
/// this install and the issued client id is reused for later sign-ins of the account.
/// </summary>
internal sealed record ChatGptCredential
{
    [JsonIgnore]
    internal AccountLogin Login { get; init; } = new();

    public string HostId { get; init; } = "urn:uuid:" + Guid.NewGuid().ToString("D");
    public string? ClientId { get; init; }
    public string? Subject { get; init; }
    public string? Email { get; init; }
    public string? Plan { get; init; }
    public string? IdToken { get; init; }
    public string? AccessToken { get; init; }
    public string? RefreshToken { get; init; }
    public long ExpiresAt { get; init; }
    public long SavedAt { get; init; }
    public List<string> Scopes { get; init; } = [];

    [JsonIgnore]
    public bool SignedIn => !string.IsNullOrWhiteSpace(RefreshToken) && !string.IsNullOrWhiteSpace(ClientId);

    public ChatGptCredential SignedOut() => this with
    {
        IdToken = null,
        AccessToken = null,
        RefreshToken = null,
        ExpiresAt = 0,
        Scopes = []
    };
}

/// <summary>
/// Sign in with ChatGPT for open-source agents (SIWC).
/// Public PKCE client with dynamic registration, loopback redirect, ID-token validation,
/// and rotating refresh tokens serialized by one semaphore.
/// </summary>
public sealed class ChatGptAccount : IAccountSession
{
    public const string ProviderDisplayName = "ChatGPT Account";
    private const string DynamicClient = "dynamic_agent_client";
    private const string AgentName = "Agora";
    private const int DefaultPreferredPort = 1455;
    private const string CallbackPath = "/auth/callback";
    private const string Resource = "https://api.openai.com/v1";
    private const string DirectScope = "chatgpt.tokens.use.direct";
    private const string Scope = "openid profile email offline_access resource.invoke " + DirectScope;
    private const long RefreshMarginMs = 2 * 60 * 1000L;
    private const long RecentRefreshMs = 10_000L;
    private static readonly TimeSpan DefaultSignInTimeout = TimeSpan.FromMinutes(10);
    private const int MaxRestarts = 2;

    private static readonly HashSet<string> SessionEndedErrors = new(StringComparer.Ordinal)
    {
        "invalid_grant",
        "refresh_token_expired",
        "refresh_token_reused",
        "refresh_token_invalidated",
        "token_revoked"
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    internal Func<string> DisplayLanguage { private get; init; } = () => ToolStrings.Language(null);
    private readonly IOAuthCredentialStore store;
    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly OpenAiOidc oidc;
    private readonly Action<string> openBrowser;
    private readonly int preferredPort;
    private readonly TimeSpan signInTimeout;
    private readonly SemaphoreSlim mutex = new(1, 1);

    private volatile ChatGptCredential record;
    private volatile OAuthAccountState state;

    public string ProviderName => ProviderDisplayName;
    public OAuthAccountState State => state;
    public event Action<OAuthAccountState>? StateChanged;
    public IReadOnlyList<AccountDetailKind> DetailKinds { get; } = [AccountDetailKind.Plan];
    public bool SignedIn => record.SignedIn;
    AccountLogin? IAccountSession.Login => record is { SignedIn: true } current ? current.Login : null;

    internal ChatGptAccount(
        IOAuthCredentialStore store,
        HttpClient http,
        TimeProvider? clock = null,
        OpenAiOidc? oidc = null,
        Action<string>? openBrowser = null,
        int preferredPort = DefaultPreferredPort,
        TimeSpan? signInTimeout = null)
    {
        this.store = store;
        this.http = http;
        this.clock = clock ?? TimeProvider.System;
        this.oidc = oidc ?? new OpenAiOidc();
        this.openBrowser = openBrowser ?? OAuthHelpers.OpenSystemBrowser;
        this.preferredPort = preferredPort;
        this.signInTimeout = signInTimeout ?? DefaultSignInTimeout;
        record = Load();
        state = StateOf(record);
    }

    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
        AccessTokenAsync(record.Login, cancellationToken);

    async Task<IReadOnlyDictionary<string, string>> IAccountSession.HeadersAsync(AccountLogin login, CancellationToken token)
    {
        var access = await AccessTokenAsync(login, token).ConfigureAwait(false)
            ?? throw new IOException("Not signed in to ChatGPT");
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer " + access };
    }

    private async Task<string?> AccessTokenAsync(AccountLogin login, CancellationToken cancellationToken)
    {
        await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = record;
            if (!current.SignedIn || current.Login != login) return null;
            if (!string.IsNullOrWhiteSpace(current.AccessToken) && NowMs() < current.ExpiresAt - RefreshMarginMs)
                return current.AccessToken;
            return await RefreshLockedAsync(current, cancellationToken).ConfigureAwait(false);
        }
        finally { mutex.Release(); }
    }

    public async Task RefreshDetailsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { }
    }

    public Task<bool> OnUnauthorizedAsync(CancellationToken cancellationToken = default) =>
        ReauthorizeAsync(record.Login, cancellationToken);

    Task<bool> IAccountSession.ReauthorizeAsync(AccountLogin login, CancellationToken token) =>
        ReauthorizeAsync(login, token);

    private async Task<bool> ReauthorizeAsync(AccountLogin login, CancellationToken cancellationToken)
    {
        await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = record;
            if (!current.SignedIn || current.Login != login) return false;
            // A concurrent request already rotated the token after this one was sent.
            if (NowMs() - current.SavedAt < RecentRefreshMs) return true;
            return await RefreshLockedAsync(current, cancellationToken).ConfigureAwait(false) is not null;
        }
        finally { mutex.Release(); }
    }

    public async Task SignInAsync(CancellationToken cancellationToken = default)
    {
        Publish(state with { Busy = true, Error = null });
        try
        {
            var result = await AuthorizeAsync(record, cancellationToken).ConfigureAwait(false);
            await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { Save(result with { Login = new() }); }
            finally { mutex.Release(); }
            Publish(StateOf(record));
        }
        catch (TimeoutException)
        {
            Publish(StateOf(record) with { Error = "Sign-in timed out" });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Publish(StateOf(record));
            throw;
        }
        catch (Exception error)
        {
            Publish(StateOf(record) with { Error = string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message });
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        ChatGptCredential current;
        await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = record;
            Save(current.SignedOut());
        }
        finally { mutex.Release(); }
        Publish(StateOf(record));
        if (string.IsNullOrWhiteSpace(current.RefreshToken) || string.IsNullOrWhiteSpace(current.ClientId))
            return;
        try
        {
            var endpoint = await oidc.GetRevocationEndpointAsync(http, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(endpoint)) return;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = current.RefreshToken,
                    ["token_type_hint"] = "refresh_token",
                    ["client_id"] = current.ClientId
                })
            };
            await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { }
    }

    private sealed class Attempt(string? clientId)
    {
        public string? ClientId { get; } = clientId;
        public string Verifier { get; } = Pkce.RandomToken(48);
        public string State { get; } = Pkce.RandomToken();
        public string Nonce { get; } = Pkce.RandomToken();
    }

    private sealed class InvalidGrantException(string clientId, string message) : OAuthException(message)
    {
        public string ClientId { get; } = clientId;
    }

    private sealed class SessionEndedException(string? code, string message) : OAuthException(message)
    {
        public string? Code { get; } = code;
    }

    private string AuthorizeUrl(ChatGptCredential previous, Attempt attempt, string redirectUri)
    {
        var query = new List<KeyValuePair<string, string>>();
        string? registered = attempt.ClientId;
        if (registered is not null)
        {
            query.Add(new("client_id", registered));
        }
        else
        {
            query.Add(new("client_id", DynamicClient));
            query.Add(new("agent_name_hint", AgentName));
        }
        query.Add(new("ext_agent_host_id", previous.HostId));
        if (registered is not null && !string.IsNullOrWhiteSpace(previous.Email))
            query.Add(new("login_hint", previous.Email));
        query.Add(new("response_type", "code"));
        query.Add(new("redirect_uri", redirectUri));
        query.Add(new("scope", Scope));
        query.Add(new("resource", Resource));
        query.Add(new("state", attempt.State));
        query.Add(new("nonce", attempt.Nonce));
        query.Add(new("code_challenge", Pkce.Challenge(attempt.Verifier)));
        query.Add(new("code_challenge_method", "S256"));
        string encoded = string.Join("&", query.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        return oidc.Issuer + "/api/accounts/authorize?" + encoded;
    }

    private async Task<ChatGptCredential> AuthorizeAsync(ChatGptCredential previous, CancellationToken cancellationToken)
    {
        using var server = LoopbackCallbackServer.Open(preferredPort);
        string redirectUri = $"http://127.0.0.1:{server.Port}{CallbackPath}";
        var attempt = new Attempt(string.IsNullOrWhiteSpace(previous.ClientId) ? null : previous.ClientId);
        openBrowser(AuthorizeUrl(previous, attempt, redirectUri));

        using var timeout = new CancellationTokenSource(signInTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        int restarts = 0;
        ChatGptCredential? signedIn = null;
        while (signedIn is null)
        {
            var current = attempt;
            (ChatGptCredential? Credential, Exception? Error)? outcome;
            try
            {
                outcome = await server.AwaitAsync<(ChatGptCredential? Credential, Exception? Error)?>(CallbackPath, async parameters =>
                {
                    try
                    {
                        var credential = await HandleCallbackAsync(previous, current, parameters, redirectUri, linked.Token).ConfigureAwait(false);
                        return ((credential, null), AccountPresentation.Page(DisplayLanguage()));
                    }
                    catch (InvalidGrantException invalidGrant) when (restarts < MaxRestarts)
                    {
                        restarts++;
                        var next = new Attempt(invalidGrant.ClientId);
                        attempt = next;
                        return (null, new CallbackReply.Redirect(AuthorizeUrl(previous, next, redirectUri)));
                    }
                    catch (Exception error)
                    {
                        string message = string.IsNullOrWhiteSpace(error.Message) ? "Unknown error" : error.Message;
                        return ((null, error), AccountPresentation.Page(DisplayLanguage(), message));
                    }
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Sign-in timed out");
            }

            if (outcome is { } resolved)
            {
                if (resolved.Error is not null) throw resolved.Error;
                signedIn = resolved.Credential!;
            }
        }
        return signedIn;
    }

    private async Task<ChatGptCredential> HandleCallbackAsync(
        ChatGptCredential previous,
        Attempt attempt,
        IReadOnlyDictionary<string, string> parameters,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        if (!parameters.TryGetValue("state", out var receivedState) || !string.Equals(receivedState, attempt.State, StringComparison.Ordinal))
            throw new OAuthException("Sign-in state mismatch");
        if (parameters.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            if (string.Equals(error, "access_denied", StringComparison.Ordinal))
                throw new OAuthException("ChatGPT sign-in was cancelled");
            parameters.TryGetValue("error_description", out var description);
            throw new OAuthException(!string.IsNullOrWhiteSpace(description) ? description : error);
        }
        if (!parameters.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
            throw new OAuthException("Callback has no authorization code");
        string? registered = attempt.ClientId;
        parameters.TryGetValue("client_id", out var rawIssued);
        string? issued = string.IsNullOrWhiteSpace(rawIssued) ? null : rawIssued;
        string clientId;
        if (registered is null)
        {
            if (issued is null || string.Equals(issued, DynamicClient, StringComparison.Ordinal))
                throw new OAuthException("Registration did not return a client id");
            clientId = issued;
        }
        else if (issued is not null && !string.Equals(issued, registered, StringComparison.Ordinal))
        {
            throw new OAuthException("Callback returned a different client id");
        }
        else clientId = registered;

        parameters.TryGetValue("scope", out var callbackScope);
        try
        {
            return await ExchangeAsync(previous, clientId, code, attempt.Verifier, redirectUri, attempt.Nonce, callbackScope, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SessionEndedException ended)
        {
            if (string.Equals(ended.Code, "invalid_grant", StringComparison.Ordinal))
                throw new InvalidGrantException(clientId, ended.Message);
            throw new OAuthException(string.IsNullOrWhiteSpace(ended.Message) ? "Sign-in failed" : ended.Message);
        }
    }

    private async Task<ChatGptCredential> ExchangeAsync(
        ChatGptCredential previous,
        string clientId,
        string code,
        string verifier,
        string redirectUri,
        string nonce,
        string? callbackScope,
        CancellationToken cancellationToken)
    {
        var tokens = await TokenRequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["resource"] = Resource
        }, cancellationToken).ConfigureAwait(false);

        string idToken = OAuthHelpers.JsonString(tokens, "id_token")
            ?? throw new OAuthException("Token response has no ID token");
        var identity = await OpenAiIdToken.VerifyAsync(idToken, clientId, nonce, NowMs(), oidc, http, cancellationToken)
            .ConfigureAwait(false);
        if (previous.SignedIn && !string.IsNullOrEmpty(previous.Subject) && !string.Equals(previous.Subject, identity.Subject, StringComparison.Ordinal))
            throw new OAuthException("A different ChatGPT account signed in; sign out first");

        string rawScopes = OAuthHelpers.JsonString(tokens, "scope") ?? callbackScope ?? "";
        var scopes = rawScopes.Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!scopes.Contains(DirectScope, StringComparer.Ordinal))
            throw new OAuthException("ChatGPT plan use was not granted. Enable it for this agent and sign in again.");

        var updated = previous with
        {
            ClientId = clientId,
            Subject = identity.Subject,
            Email = identity.Email,
            Plan = identity.Plan,
            IdToken = idToken
        };
        return WithTokens(updated, tokens, scopes);
    }

    private async Task<string?> RefreshLockedAsync(ChatGptCredential current, CancellationToken cancellationToken)
    {
        JsonObject tokens;
        try
        {
            tokens = await TokenRequestAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = current.ClientId ?? "",
                ["refresh_token"] = current.RefreshToken ?? "",
                ["resource"] = Resource
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (SessionEndedException)
        {
            Save(current.SignedOut());
            Publish(StateOf(record) with { Error = "ChatGPT session ended; sign in again" });
            return null;
        }
        var scopes = OAuthHelpers.JsonString(tokens, "scope")?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList()
            ?? current.Scopes;
        Save(WithTokens(current, tokens, scopes));
        var refreshed = StateOf(record);
        Publish(state with { Details = refreshed.Details, PlanAccessGranted = refreshed.PlanAccessGranted });
        return record.AccessToken;
    }

    private ChatGptCredential WithTokens(ChatGptCredential current, JsonObject tokens, List<string> scopes)
    {
        long now = NowMs();
        long expiresIn = OAuthHelpers.JsonLong(tokens, "expires_in") ?? 3600L;
        string accessToken = OAuthHelpers.JsonString(tokens, "access_token")
            ?? throw new OAuthException("Token response has no access token");
        string refreshToken = OAuthHelpers.JsonString(tokens, "refresh_token")
            ?? current.RefreshToken
            ?? throw new OAuthException("Token response has no refresh token");
        string? idToken = OAuthHelpers.JsonString(tokens, "id_token") ?? current.IdToken;
        return current with
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            IdToken = idToken,
            ExpiresAt = now + expiresIn * 1000L,
            SavedAt = now,
            Scopes = scopes
        };
    }

    private async Task<JsonObject> TokenRequestAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, oidc.Issuer + "/api/accounts/oauth/token")
        {
            Content = new FormUrlEncodedContent(form)
        };
        var (code, text) = await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
        var parsed = OAuthHelpers.ParseObject(text);
        if (code is >= 200 and <= 299)
            return parsed ?? throw new OAuthException("Unreadable token response");
        string? error = OAuthHelpers.JsonString(parsed, "error")
            ?? OAuthHelpers.JsonString(parsed?["error"] as JsonObject, "code");
        string description = OAuthHelpers.JsonString(parsed, "error_description") ?? error ?? $"HTTP {code}";
        if ((error is not null && SessionEndedErrors.Contains(error)) || code == 401)
            throw new SessionEndedException(error, description);
        throw new OAuthException(description);
    }

    private ChatGptCredential Load()
    {
        string? json = store.Read();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonSerializer.Deserialize<ChatGptCredential>(json, SerializerOptions) is { } loaded)
                    return loaded;
            }
            catch (JsonException) { }
        }
        return new ChatGptCredential();
    }

    private void Save(ChatGptCredential next)
    {
        store.Write(JsonSerializer.Serialize(next, SerializerOptions));
        record = next;
    }

    private static OAuthAccountState StateOf(ChatGptCredential credential)
    {
        var details = new List<AccountDetail>();
        if (credential.SignedIn)
        {
            string? plan = OpenAiIdToken.DisplayPlan(credential.AccessToken)
                ?? OpenAiIdToken.DisplayPlan(credential.IdToken)
                ?? credential.Plan;
            if (!string.IsNullOrWhiteSpace(plan) && !string.Equals(plan, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                string formatted = char.ToUpper(plan[0], CultureInfo.InvariantCulture) + plan[1..];
                details.Add(new AccountDetail(AccountDetailKind.Plan, formatted));
            }
        }
        return new OAuthAccountState(
            SignedIn: credential.SignedIn,
            Account: credential.SignedIn ? credential.Email : null,
            Busy: false,
            Error: null,
            Details: details,
            PlanAccessGranted: credential.SignedIn && credential.Scopes.Contains(DirectScope, StringComparer.Ordinal));
    }

    private void Publish(OAuthAccountState next)
    {
        state = next;
        StateChanged?.Invoke(next);
    }

    private long NowMs() => clock.GetUtcNow().ToUnixTimeMilliseconds();
}
