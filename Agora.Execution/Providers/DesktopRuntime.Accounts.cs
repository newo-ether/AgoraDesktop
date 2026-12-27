using System.Reflection;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private readonly object accountGate = new();
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Running)> accountActions = new(StringComparer.Ordinal);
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
            if (Volatile.Read(ref exiting) == 0)
            {
                try { RefreshProviderBindings(); }
                catch (Exception) { }
            }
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
        if (account is null) return;
        EnsureBuiltInProviderListed(providerName);
        LaunchAccountAction(providerName, token => account.SignInAsync(token));
    }

    public void StartAccountSignOut(string providerName)
    {
        var account = GetAccount(providerName);
        if (account is null) return;
        LaunchAccountAction(providerName, token => account.SignOutAsync(token));
    }

    public void CancelAccountAction(string providerName)
    {
        CancellationTokenSource? previous;
        lock (accountGate)
        {
            if (!accountActions.Remove(providerName, out var entry)) return;
            previous = entry.Stop;
        }
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void LaunchAccountAction(string providerName, Func<CancellationToken, Task> action)
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? previous = null;
        Task? previousTask = null;
        lock (accountGate)
        {
            if (accountActions.TryGetValue(providerName, out var existing))
            {
                previous = existing.Stop;
                previousTask = existing.Running;
            }
            Task running = RunAsync();
            accountActions[providerName] = (next, running);
        }
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }

        async Task RunAsync()
        {
            try
            {
                if (previousTask is not null)
                {
                    try { await previousTask.ConfigureAwait(false); }
                    catch (Exception) { }
                }
                await action(next.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            finally
            {
                lock (accountGate)
                {
                    if (accountActions.TryGetValue(providerName, out var current) && ReferenceEquals(current.Stop, next))
                        accountActions.Remove(providerName);
                }
                next.Dispose();
            }
        }
    }

    private async Task StopAccountsAsync()
    {
        (CancellationTokenSource Stop, Task Running)[] pending;
        lock (accountGate)
        {
            pending = [.. accountActions.Values];
            accountActions.Clear();
        }
        foreach (var (stop, _) in pending)
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        foreach (var (_, running) in pending)
        {
            try { await running.ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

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
