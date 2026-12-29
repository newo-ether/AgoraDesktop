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
            if (Volatile.Read(ref exiting) == 0) AccountStateChanged?.Invoke(account.ProviderName, state);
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

    private async Task<IReadOnlyDictionary<string, string>> ResolveAccountHeadersAsync(string providerName, CancellationToken cancellationToken)
    {
        if (string.Equals(providerName, ChatGptAccount.ProviderDisplayName, StringComparison.Ordinal))
        {
            string token = await chatGptAccount.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Not signed in to ChatGPT");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = "Bearer " + token
            };
        }
        if (string.Equals(providerName, DeepSeekAccount.ProviderDisplayName, StringComparison.Ordinal))
        {
            string token = await deepSeekAccount.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Not signed in to DeepSeek");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [DeepSeekAccount.TokenHeader] = token,
                ["User-Agent"] = deepSeekAccount.UserAgent
            };
        }
        if (providerName == OpenCodeAccount.ProviderDisplayName)
            return await openCodeAccount.HeadersAsync(cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("Unknown account provider: " + providerName);
    }

    private Task<bool> ReauthorizeAccountAsync(string providerName, CancellationToken cancellationToken)
    {
        var account = GetAccount(providerName);
        return account is null ? Task.FromResult(false) : account.OnUnauthorizedAsync(cancellationToken);
    }
}
