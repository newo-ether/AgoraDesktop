using System.Reflection;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private readonly AccountActions accountActions = new();
    private ChatGptAccount chatGptAccount = null!;
    private DeepSeekAccount deepSeekAccount = null!;
    private OpenCodeAccount openCodeAccount = null!;

    public event Action<string, OAuthAccountState>? AccountStateChanged;

    private void InitializeAccounts(TimeProvider? clock)
    {
        string appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
        chatGptAccount = new ChatGptAccount(new ProtectedOAuthCredentialStore(Paths.Root, "chatgpt", LocalProtection), http, clock);
        deepSeekAccount = new DeepSeekAccount(new ProtectedOAuthCredentialStore(Paths.Root, "deepseek", LocalProtection), http, appVersion);
        openCodeAccount = new OpenCodeAccount(new ProtectedOAuthCredentialStore(Paths.Root, "opencode", LocalProtection), http, clock);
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
        RefreshProviderBindings();
    }

    private void AttachAccountEvents(IOAuthAccount account)
    {
        account.StateChanged += state =>
        {
            if (Volatile.Read(ref exiting) != 0 || !ReferenceEquals(account, GetAccount(account.ProviderName))) return;
            try { RefreshProviderBindings(); }
            catch (Exception error) { AccountActions.Report("binding refresh", error); }
            if (Volatile.Read(ref exiting) == 0 && ReferenceEquals(account, GetAccount(account.ProviderName)) &&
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

    public void EnsureBuiltInProviderListed(string providerName)
    {
        lock (automationGate)
        {
            var providers = ReadProviders().ToList();
            if (providers.Any(p => string.Equals(p.Name, providerName, StringComparison.Ordinal))) return;
            var option = DesktopProviderCatalog.ConfigurableBuiltIns
                .FirstOrDefault(item => string.Equals(item.Name, providerName, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(option.Name)) return;
            providers.Add(new DesktopProviderInfo(option.Name, option.Protocol, option.BaseUrl, true, []));
            Settings.Update(root => WriteProviders(root, providers));
            ProviderEdited(providerName, providerName);
        }
    }

    public void StartAccountSignIn(string providerName)
    {
        var account = GetAccount(providerName);
        if (account is null || Volatile.Read(ref exiting) != 0) return;
        EnsureBuiltInProviderListed(providerName);
        _ = accountActions.Start(providerName, account.SignInAsync);
    }

    public void StartAccountSignOut(string providerName)
    {
        var account = GetAccount(providerName);
        if (account is null || Volatile.Read(ref exiting) != 0) return;
        _ = accountActions.Start(providerName, account.SignOutAsync);
    }

    public void CancelAccountAction(string providerName) => accountActions.Cancel(providerName);

    private AccountBinding? BindAccount(string name)
    {
        lock (automationGate)
            return Volatile.Read(ref exiting) == 0 && GetAccount(name) is IAccountSession { Login: { } login } account
                ? new(this, account, login, providerRevisions.GetValueOrDefault(name).Connection) : null;
    }

    IProviderModelSync? IProviderAccounts.CaptureAccountSync(string name, OAuthAccountState expected)
    {
        lock (automationGate)
        {
            var binding = BindAccount(name);
            return ReferenceEquals(GetAccount(name)?.State, expected) ? binding : null;
        }
    }

    // Capture one login for the entire request, including retries and model-list commit.
    // Account implementations check the same identity inside their token rotation gates.
    internal sealed class AccountBinding(DesktopRuntime runtime, IAccountSession account, AccountLogin login, long connection)
        : IProviderModelSync
    {
        Task<DesktopModelFetchResult> IProviderModelSync.SyncProviderModelsAsync(string name, CancellationToken token) =>
            name == account.ProviderName ? runtime.FetchModelsAsync(name, null, null, token, this)
                : throw new InvalidOperationException("Failed to submit. Please try again.");

        public bool Current
        {
            get
            {
                // Hold the catalog lock only for identity checks, never while rotating a token.
                lock (runtime.automationGate)
                    return Volatile.Read(ref runtime.exiting) == 0 &&
                        runtime.providerRevisions.GetValueOrDefault(account.ProviderName).Connection == connection &&
                        ReferenceEquals(runtime.GetAccount(account.ProviderName), account) && account.Login == login;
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
}
