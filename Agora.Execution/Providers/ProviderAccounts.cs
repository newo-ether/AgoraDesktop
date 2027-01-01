using System.Reflection;

namespace Agora.Execution;

// The account action drain is independent of the key-store drain.
internal sealed class ProviderAccounts(Func<bool> stopping, Action refresh)
{
    internal Task CloseAsync() => accountActions.CloseAsync();

    private readonly AccountActions accountActions = new();
    private ChatGptAccount chatGptAccount = null!;
    private DeepSeekAccount deepSeekAccount = null!;
    private OpenCodeAccount openCodeAccount = null!;

    public event Action<string, OAuthAccountState>? AccountStateChanged;

    internal void Initialize(string root, IRecordProtection protection, HttpClient http, TimeProvider? clock, Func<string> language)
    {
        string appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
        chatGptAccount = new ChatGptAccount(new ProtectedOAuthCredentialStore(root, "chatgpt", protection), http, clock) { DisplayLanguage = language };
        deepSeekAccount = new DeepSeekAccount(new ProtectedOAuthCredentialStore(root, "deepseek", protection), http, appVersion) { DisplayLanguage = language };
        openCodeAccount = new OpenCodeAccount(new ProtectedOAuthCredentialStore(root, "opencode", protection), http, clock);
        AttachAccountEvents(chatGptAccount);
        AttachAccountEvents(deepSeekAccount);
        AttachAccountEvents(openCodeAccount);
    }

    internal void SetAccountsForTest(ChatGptAccount? chatGpt = null, DeepSeekAccount? deepSeek = null, OpenCodeAccount? openCode = null)
    {
        if (chatGpt is not null)
        {
            chatGptAccount = chatGpt;
            AttachAccountEvents(chatGptAccount);
        }
        if (deepSeek is not null)
        {
            deepSeekAccount = deepSeek;
            AttachAccountEvents(deepSeekAccount);
        }
        if (openCode is not null)
        {
            openCodeAccount = openCode;
            AttachAccountEvents(openCodeAccount);
        }
        refresh();
    }

    private void AttachAccountEvents(IOAuthAccount account)
    {
        account.StateChanged += state =>
        {
            if (stopping() || !ReferenceEquals(account, GetAccount(account.ProviderName))) return;
            try { refresh(); }
            catch (Exception error) { AccountActions.Report("binding refresh", error); }
            if (!stopping() && ReferenceEquals(account, GetAccount(account.ProviderName)) &&
                ReferenceEquals(state, account.State))
                AccountStateChanged?.Invoke(account.ProviderName, state);
        };
    }

    public IOAuthAccount? GetAccount(string providerName) => providerName switch
    {
        ChatGptAccount.ProviderDisplayName => chatGptAccount,
        DeepSeekAccount.ProviderDisplayName => deepSeekAccount,
        OpenCodeAccount.ProviderDisplayName => openCodeAccount,
        _ => null
    };

    public void StartAccountSignIn(string providerName, Action<string> ensureListed, Func<string, bool> available)
    {
        var account = GetAccount(providerName);
        if (account is null || stopping()) return;
        // Register before leaving the caller. Listing and account state events
        // can both synchronously refresh a platform credential store.
        _ = accountActions.Start(providerName, token => Task.Run(async () =>
        {
            if (!ReferenceEquals(GetAccount(providerName), account)) return;
            ensureListed(providerName);
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(GetAccount(providerName), account) && available(providerName))
                await account.SignInAsync(token).ConfigureAwait(false);
        }, token));
    }

    public void StartAccountSignOut(string providerName)
    {
        var account = GetAccount(providerName);
        if (account is null || stopping()) return;
        var login = (account as IAccountSession)?.Login;
        _ = accountActions.Start(providerName, token => Task.Run(() =>
            ReferenceEquals(GetAccount(providerName), account) && (account as IAccountSession)?.Login == login
                ? account.SignOutAsync(token) : Task.CompletedTask));
    }

    public void CancelAccountAction(string providerName) => accountActions.Cancel(providerName);
}

// The HTTP request, retry and model commit share one login and connection.
internal sealed class AccountBinding(ProviderPublication state, IAccountSession account, AccountLogin login, long connection)
{
    internal AccountBinding ForNextConnection() => new(state, account, login, connection + 1);

    public bool Current
    {
        get
        {
            // Hold the catalog lock only for identity checks, never while rotating a token.
            lock (state.Gate)
                return !state.Stopping &&
                    state.Revision(account.ProviderName).Connection == connection &&
                    ReferenceEquals(state.Accounts.GetAccount(account.ProviderName), account) && account.Login == login;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveHeadersAsync(CancellationToken token)
    {
        if (!Current) throw new OAuthException("Account changed. Please try again.");
        var headers = await account.HeadersAsync(login, token).ConfigureAwait(false);
        if (!Current) throw new OAuthException("Account changed. Please try again.");
        return headers;
    }

    public async Task<bool> ReauthorizeAsync(CancellationToken token) =>
        Current && await account.ReauthorizeAsync(login, token).ConfigureAwait(false) && Current;
}
