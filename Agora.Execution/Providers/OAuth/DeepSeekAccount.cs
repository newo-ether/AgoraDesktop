using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal sealed record DeepSeekCredential
{
    public string DeviceId { get; init; } = Guid.NewGuid().ToString("D");
    public string? Token { get; init; }
    public string? Account { get; init; }
}

/// <summary>
/// DeepSeek account sign-in using the DeepSeek Harness platform protocol.
/// The token goes in <c>x-dsh-auth-token</c> without a Bearer prefix and has no expiry or refresh;
/// HTTP 401 or platform code 40003 ends the session.
/// </summary>
public sealed class DeepSeekAccount : IOAuthAccount
{
    public const string ProviderDisplayName = "DeepSeek Account";
    public const string TokenHeader = "x-dsh-auth-token";
    private const string DefaultOrigin = "https://platform.deepseek.com";
    private const int UnauthorizedCode = 40003;
    private const int DefaultPreferredPort = 1456;
    private const string CallbackPath = "/oauth/callback";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IOAuthCredentialStore store;
    private readonly HttpClient http;
    private readonly string appVersion;
    private readonly Uri origin;
    private readonly Action<string> openBrowser;
    private readonly int preferredPort;
    private readonly object saveGate = new();

    private volatile DeepSeekCredential record;
    private volatile IReadOnlyList<AccountDetail> details = [];
    private volatile OAuthAccountState state;

    public string ProviderName => ProviderDisplayName;
    public string UserAgent => "Agora/" + appVersion;
    public OAuthAccountState State => state;
    public event Action<OAuthAccountState>? StateChanged;
    public IReadOnlyList<AccountDetailKind> DetailKinds { get; } = [AccountDetailKind.Balance, AccountDetailKind.BonusBalance];
    public bool SignedIn => !string.IsNullOrWhiteSpace(record.Token);

    internal DeepSeekAccount(
        IOAuthCredentialStore store,
        HttpClient http,
        string appVersion,
        string origin = DefaultOrigin,
        Action<string>? openBrowser = null,
        int preferredPort = DefaultPreferredPort)
    {
        this.store = store;
        this.http = http;
        this.appVersion = string.IsNullOrWhiteSpace(appVersion) ? "1.0.0" : appVersion;
        this.origin = new Uri(origin.TrimEnd('/'));
        this.openBrowser = openBrowser ?? OAuthHelpers.OpenSystemBrowser;
        this.preferredPort = preferredPort;
        record = Load();
        state = StateOf(record);
    }

    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(string.IsNullOrWhiteSpace(record.Token) ? null : record.Token);

    public Task<bool> OnUnauthorizedAsync(CancellationToken cancellationToken = default)
    {
        if (SignedIn)
        {
            details = [];
            Save(record with { Token = null, Account = null });
            Publish(StateOf(record) with { Error = "DeepSeek session ended; sign in again" });
        }
        return Task.FromResult(false);
    }

    public async Task SignInAsync(CancellationToken cancellationToken = default)
    {
        Publish(state with { Busy = true, Error = null });
        try
        {
            await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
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
        string? token = record.Token;
        details = [];
        Save(record with { Token = null, Account = null });
        Publish(StateOf(record));
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, origin.AbsoluteUri.TrimEnd('/') + "/auth-api/v0/users/logout");
            ApplyClientHeaders(request);
            request.Headers.TryAddWithoutValidation(TokenHeader, token);
            request.Content = new ByteArrayContent([]);
            await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { }
    }

    public async Task RefreshDetailsAsync(CancellationToken cancellationToken = default)
    {
        string? token = record.Token;
        if (string.IsNullOrWhiteSpace(token)) return;
        JsonObject? summary;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, origin.AbsoluteUri.TrimEnd('/') + "/api/v0/users/get_user_summary");
            ApplyClientHeaders(request);
            request.Headers.TryAddWithoutValidation(TokenHeader, token);
            var (code, text) = await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
            if (code == 401)
            {
                if (string.Equals(record.Token, token, StringComparison.Ordinal))
                    await OnUnauthorizedAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            var root = OAuthHelpers.ParseObject(text);
            int? rootCode = OAuthHelpers.JsonInt(root, "code");
            if (rootCode == UnauthorizedCode)
            {
                if (string.Equals(record.Token, token, StringComparison.Ordinal))
                    await OnUnauthorizedAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            var data = root?["data"] as JsonObject;
            int? bizCode = OAuthHelpers.JsonInt(data, "biz_code");
            if (code is < 200 or > 299 || rootCode != 0 || bizCode != 0) return;
            summary = data?["biz_data"] as JsonObject;
            if (summary is null) return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return; }

        var next = new List<AccountDetail>();
        if (FormatWallets(summary["normal_wallets"]) is { } normal)
            next.Add(new AccountDetail(AccountDetailKind.Balance, normal));
        if (FormatWallets(summary["bonus_wallets"]) is { } bonus)
            next.Add(new AccountDetail(AccountDetailKind.BonusBalance, bonus));
        if (!string.Equals(record.Token, token, StringComparison.Ordinal)) return;
        details = next;
        Publish(state with { Details = next });
    }

    internal static string? FormatWallets(JsonNode? element)
    {
        if (element is not JsonArray wallets) return null;
        var sums = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var wallet in wallets)
        {
            if (wallet is not JsonObject obj) return null;
            string? currency = OAuthHelpers.JsonString(obj, "currency");
            string? balanceText = OAuthHelpers.JsonString(obj, "balance");
            if (string.IsNullOrEmpty(currency) || string.IsNullOrEmpty(balanceText) ||
                !decimal.TryParse(balanceText, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out decimal amount))
                return null;
            if (!sums.TryGetValue(currency, out decimal existing))
                order.Add(currency);
            sums[currency] = existing + amount;
        }
        if (order.Count == 0) return "\u00a50.00";
        return string.Join(" \u00b7 ", order.Select(currency =>
        {
            string symbol = currency switch { "CNY" => "\u00a5", "USD" => "$", _ => currency + " " };
            decimal roundedDown = Math.Floor(sums[currency] * 100m) / 100m;
            return symbol + roundedDown.ToString("0.00", CultureInfo.InvariantCulture);
        }));
    }

    private async Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        string verifier = Pkce.RandomToken(48);
        string expectedState = Pkce.RandomToken();
        using var server = LoopbackCallbackServer.Open(preferredPort);
        string redirectUri = $"http://127.0.0.1:{server.Port}{CallbackPath}";
        var init = await PlatformAsync("auth_init", new JsonObject
        {
            ["code_challenge"] = Pkce.Challenge(verifier),
            ["code_challenge_method"] = "S256",
            ["state"] = expectedState,
            ["redirect_uri"] = redirectUri,
            ["locale"] = WireLocale(),
            ["login_source"] = "web"
        }, cancellationToken).ConfigureAwait(false);

        string? authorizeUrl = OAuthHelpers.JsonString(init, "authorize_url");
        if (string.IsNullOrWhiteSpace(authorizeUrl) || !IsPlatformUrl(authorizeUrl, "/dsh/authorize"))
            throw new OAuthException("DeepSeek returned an unexpected sign-in page");
        string? authorizeId = OAuthHelpers.JsonString(init, "authorize_id");
        int expiresInSeconds = OAuthHelpers.JsonInt(init, "expires_in") ?? 600;
        openBrowser(authorizeUrl);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, expiresInSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            var outcome = await server.AwaitAsync<(string? Redirect, Exception? Error)>(CallbackPath, async parameters =>
            {
                try
                {
                    if (!parameters.TryGetValue("state", out var gotState) || !string.Equals(gotState, expectedState, StringComparison.Ordinal))
                        throw new OAuthException("Sign-in state mismatch");
                    if (!parameters.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                        throw new OAuthException("Callback has no authorization code");
                    string completion = await ExchangeAsync(code, verifier, redirectUri, linked.Token).ConfigureAwait(false);
                    return ((completion, null), new CallbackReply.Redirect(completion));
                }
                catch (Exception error)
                {
                    string message = string.IsNullOrWhiteSpace(error.Message) ? "Unknown error" : error.Message;
                    return ((null, error), new CallbackReply.Page("Sign-in failed", message));
                }
            }, linked.Token).ConfigureAwait(false);

            if (outcome.Error is not null) throw outcome.Error;
        }
        catch (Exception error)
        {
            bool timedOut = error is OperationCanceledException && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            if (!string.IsNullOrEmpty(authorizeId) && !SignedIn)
            {
                try
                {
                    using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await PlatformAsync("auth_cancel", new JsonObject
                    {
                        ["authorize_id"] = authorizeId,
                        ["code_verifier"] = verifier
                    }, cancelTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception) { }
            }
            if (timedOut) throw new TimeoutException("Sign-in timed out");
            throw;
        }
    }

    private async Task<string> ExchangeAsync(string code, string verifier, string redirectUri, CancellationToken cancellationToken)
    {
        var result = await PlatformAsync("auth_exchange", new JsonObject
        {
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["device_id"] = record.DeviceId,
            ["device_model"] = Environment.MachineName,
            ["os_version"] = RuntimeInformation.OSDescription
        }, cancellationToken).ConfigureAwait(false);

        string? token = OAuthHelpers.JsonString(result, "token");
        if (string.IsNullOrEmpty(token) || !IsValidToken(token))
            throw new OAuthException("DeepSeek returned no usable token");
        string? completion = OAuthHelpers.JsonString(result, "authorized_url");
        if (string.IsNullOrWhiteSpace(completion) || !IsPlatformUrl(completion, "/dsh/authorized"))
            throw new OAuthException("DeepSeek returned an unexpected completion page");

        Save(record with { Token = token, Account = AccountLabel(result["user"]) });
        return AppendLoginSource(completion);
    }

    private async Task<JsonObject> PlatformAsync(string method, JsonObject body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, origin.AbsoluteUri.TrimEnd('/') + "/auth-api/v0/dsh/" + method);
        ApplyClientHeaders(request);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var (code, text) = await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
        var root = OAuthHelpers.ParseObject(text);
        if (code is < 200 or > 299 || root is null)
            throw new OAuthException($"DeepSeek sign-in failed (HTTP {code})");
        var data = root["data"] as JsonObject;
        int? bizCode = OAuthHelpers.JsonInt(data, "biz_code");
        if (OAuthHelpers.JsonInt(root, "code") != 0 || bizCode != 0)
        {
            string? message = OAuthHelpers.JsonString(data, "biz_msg") ?? OAuthHelpers.JsonString(root, "msg");
            throw new OAuthException(!string.IsNullOrWhiteSpace(message) ? message : "DeepSeek sign-in was rejected");
        }
        return data?["biz_data"] as JsonObject ?? throw new OAuthException("DeepSeek sign-in response is empty");
    }

    private void ApplyClientHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("x-client-bundle-id", "");
        request.Headers.TryAddWithoutValidation("x-client-platform", "web");
        request.Headers.TryAddWithoutValidation("x-client-version", appVersion);
        request.Headers.TryAddWithoutValidation("x-client-locale", WireLocale());
        int offsetSeconds = (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow).TotalSeconds;
        request.Headers.TryAddWithoutValidation("x-client-timezone-offset", offsetSeconds.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    private static string? AccountLabel(JsonNode? user)
    {
        if (user is not JsonObject obj) return null;
        string? name = OAuthHelpers.JsonString(obj["id_profile"] as JsonObject, "name");
        foreach (string? candidate in new[] { name, OAuthHelpers.JsonString(obj, "mobile"), OAuthHelpers.JsonString(obj, "mobile_number"), OAuthHelpers.JsonString(obj, "email") })
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate;
        return null;
    }

    private bool IsPlatformUrl(string value, string expectedPath)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == origin.Port
            && string.Equals(uri.AbsolutePath, expectedPath, StringComparison.Ordinal)
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0;
    }

    private static string AppendLoginSource(string url)
    {
        var builder = new UriBuilder(url);
        string existing = builder.Query.TrimStart('?');
        var parts = existing.Length == 0
            ? new List<string>()
            : existing.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair => !pair.StartsWith("login_source=", StringComparison.Ordinal))
                .ToList();
        parts.Add("login_source=web");
        builder.Query = string.Join("&", parts);
        return builder.Uri.AbsoluteUri;
    }

    private static bool IsValidToken(string token)
    {
        foreach (char ch in token)
            if (ch < '\x21' || ch > '\x7e') return false;
        return true;
    }

    private static string WireLocale() =>
        string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase) ? "zh_CN" : "en_US";

    private DeepSeekCredential Load()
    {
        string? json = store.Read();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonSerializer.Deserialize<DeepSeekCredential>(json, SerializerOptions) is { } loaded)
                    return loaded;
            }
            catch (JsonException) { }
        }
        return new DeepSeekCredential();
    }

    private void Save(DeepSeekCredential next)
    {
        lock (saveGate)
        {
            store.Write(JsonSerializer.Serialize(next, SerializerOptions));
            record = next;
        }
    }

    private OAuthAccountState StateOf(DeepSeekCredential credential)
    {
        bool signedIn = !string.IsNullOrWhiteSpace(credential.Token);
        return new OAuthAccountState(
            SignedIn: signedIn,
            Account: signedIn ? credential.Account : null,
            Busy: false,
            Error: null,
            Details: signedIn ? details : []);
    }

    private void Publish(OAuthAccountState next)
    {
        state = next;
        StateChanged?.Invoke(next);
    }
}
