using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Agora.Execution.OAuthHelpers;

namespace Agora.Execution;

/// <summary>Console device authorization. Only the Go inference endpoints receive these credentials.</summary>
public sealed class OpenCodeAccount : IAccountSession
{
    public const string ProviderDisplayName = "OpenCode Account";
    public const string GoBaseUrl = "https://opencode.ai/inference/go/v1";
    private const string ClientId = "agora";
    private const string Origin = "https://opencode.ai";
    private const string Auth = Origin + "/console/auth/";
    private const string Failure = "OpenCode sign-in failed. Please try again.";
    private const string Expired = "OpenCode authorization expired. Sign in again.";
    private sealed record Session(string Access, string Refresh, long Expires, string? Organization)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal AccountLogin Login { get; init; } = new();
    }

    private readonly IOAuthCredentialStore store;
    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly Action<string> openBrowser;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    // Serialize token rotation with logout so an in-flight refresh cannot revive a removed account.
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile Session? session;
    private volatile OAuthAccountState state = new();

    public string ProviderName => ProviderDisplayName;
    public OAuthAccountState State => state;
    public bool SignedIn => session is not null;
    AccountLogin? IAccountSession.Login => session?.Login;
    public IReadOnlyList<AccountDetailKind> DetailKinds => [];
    public event Action<OAuthAccountState>? StateChanged;

    internal OpenCodeAccount(IOAuthCredentialStore store, HttpClient http, TimeProvider? clock = null,
        Action<string>? openBrowser = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.store = store;
        this.http = http;
        this.clock = clock ?? TimeProvider.System;
        this.openBrowser = openBrowser ?? OpenSystemBrowser;
        this.delay = delay ?? Task.Delay;
        try
        {
            if (store.Read() is { } text && JsonSerializer.Deserialize<Session>(text) is { } saved
                && Valid(saved.Access) && Valid(saved.Refresh) && (saved.Organization is null || Valid(saved.Organization)))
                session = saved;
        }
        catch (JsonException) { }
        Update();
    }

    private void Update(bool busy = false, string? code = null, string? error = null)
    {
        state = new(SignedIn, SignedIn ? "OpenCode Go" : null, busy, error, DeviceCode: code);
        StateChanged?.Invoke(state);
    }

    private static bool Valid(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(c => c is >= '!' and <= '~');

    private static string Required(JsonObject body, string key) =>
        JsonString(body, key) is { } value && Valid(value) ? value : throw new OAuthException(Failure);

    private async Task<JsonObject> PostAsync(string path, object body, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync(Auth + path, body, token).ConfigureAwait(false);
        var result = ParseObject(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        if (result is null || (!response.IsSuccessStatusCode && ((int)response.StatusCode != 400 || result["error"] is null)))
            throw new OAuthException(Failure);
        return result;
    }

    private Session Save(JsonObject result, Session? previous)
    {
        int seconds = JsonInt(result, "expires_in") ?? 0;
        if (seconds <= 0 || result["error"] is not null) throw new OAuthException(Failure);
        var current = new Session(Required(result, "access_token"),
            result["refresh_token"] is null && previous is not null ? previous.Refresh : Required(result, "refresh_token"),
            clock.GetUtcNow().ToUnixTimeSeconds() + seconds,
            result["org_id"] is null ? previous?.Organization : Required(result, "org_id"))
        { Login = previous?.Login ?? new() };
        store.Write(JsonSerializer.Serialize(current));
        session = current;
        return current;
    }

    public async Task SignInAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (SignedIn) return;
            Update(busy: true);
            var device = await PostAsync("device/code", new { client_id = ClientId, supports_org_scope = true },
                cancellationToken).ConfigureAwait(false);
            var code = Required(device, "user_code");
            var secret = Required(device, "device_code");
            if (!Uri.TryCreate(new Uri(Origin), Required(device, "verification_uri_complete"), out var url)
                || url.GetLeftPart(UriPartial.Path) != Origin + "/console/device"
                || code.Length > 64 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new OAuthException(Failure);

            int lifetime = Math.Min(JsonInt(device, "expires_in") ?? 0, 600);
            int interval = Math.Max(JsonInt(device, "interval") ?? 5, 1);
            if (lifetime <= interval) throw new OAuthException(Failure);
            long started = clock.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(lifetime));
            Update(busy: true, code: code);
            cancellationToken.ThrowIfCancellationRequested();
            openBrowser($"{Origin}/console/device?client_id={ClientId}&user_code={Uri.EscapeDataString(code)}");
            while (clock.GetElapsedTime(started).TotalSeconds + interval < lifetime)
            {
                await delay(TimeSpan.FromSeconds(interval), deadline.Token).ConfigureAwait(false);
                var result = await PostAsync("device/token", new
                {
                    client_id = ClientId, device_code = secret,
                    grant_type = "urn:ietf:params:oauth:grant-type:device_code"
                }, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                switch (JsonString(result, "error"))
                {
                    case "authorization_pending": continue;
                    case "slow_down": interval += 5; continue;
                    case "expired_token": Update(error: Expired); return;
                    case null:
                        Save(result, null);
                        Update();
                        return;
                    default: throw new OAuthException(Failure);
                }
            }
            Update(error: Expired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { Update(); throw; }
        catch (OperationCanceledException) { Update(error: Expired); }
        catch (Exception) { Update(error: Failure); }
        finally { gate.Release(); }
    }

    private async Task<Session?> ResolveAsync(bool force, CancellationToken token, AccountLogin? login = null)
    {
        var before = session;
        if (before is null) return null;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = session;
            if (current is null || current.Login != (login ?? before.Login)) return null;
            if ((!force || before != current) && current.Expires > clock.GetUtcNow().ToUnixTimeSeconds() + 60)
                return current;
            var result = await PostAsync("device/token", new
            {
                client_id = ClientId, grant_type = "refresh_token", refresh_token = current.Refresh
            }, token).ConfigureAwait(false);
            if (JsonString(result, "error") == "invalid_grant")
            {
                Forget();
                Update(error: Expired);
                return null;
            }
            return Save(result, current);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new OAuthException(Failure); }
        finally { gate.Release(); }
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
        (await ResolveAsync(false, cancellationToken).ConfigureAwait(false))?.Access;

    Task<IReadOnlyDictionary<string, string>> IAccountSession.HeadersAsync(AccountLogin login, CancellationToken token) =>
        HeadersAsync(token, login);

    internal async Task<IReadOnlyDictionary<string, string>> HeadersAsync(CancellationToken token, AccountLogin? login = null)
    {
        var current = await ResolveAsync(false, token, login).ConfigureAwait(false) ?? throw new OAuthException(Expired);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Bearer " + current.Access
        };
        if (current.Organization is { } org) headers["x-org-id"] = org;
        return headers;
    }

    public Task<bool> OnUnauthorizedAsync(CancellationToken cancellationToken = default) =>
        ReauthorizeAsync(session?.Login, cancellationToken);

    Task<bool> IAccountSession.ReauthorizeAsync(AccountLogin login, CancellationToken token) =>
        ReauthorizeAsync(login, token);

    private async Task<bool> ReauthorizeAsync(AccountLogin? login, CancellationToken cancellationToken)
    {
        try { return login is not null && await ResolveAsync(true, cancellationToken, login).ConfigureAwait(false) is not null; }
        catch (OAuthException) { return false; }
    }

    public Task RefreshDetailsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    private void Forget()
    {
        store.Delete();
        if (store.Read() is not null) throw new OAuthException(Failure);
        session = null;
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = session;
            try { Forget(); }
            catch (Exception) { Update(error: "OpenCode sign-out failed. Please try again."); return; }
            Update();
            if (previous is null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId, ["token_type_hint"] = "refresh_token", ["token"] = previous.Refresh
            });
            try { using var response = await http.PostAsync(Auth + "oauth/revoke", content, timeout.Token).ConfigureAwait(false); }
            catch (Exception) { /* Local removal is final even when the console is offline. */ }
        }
        finally { gate.Release(); }
    }
}
