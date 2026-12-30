using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Threading;

namespace AgoraDesktop;

// Account notifications can arrive off-thread. The subscription, sign-in edges,
// manual fetches and shutdown barrier are all owned by the UI thread.
internal sealed class ProviderModelSync(IProviderAccounts accounts) : IDisposable
{
    private readonly Dictionary<string, object> signedIn = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private int active;
    private TaskCompletionSource? idle;
    private TaskCompletionSource? closing;
    private bool subscribed;
    public IProviderAccounts Accounts => accounts;
    public bool Stopped => closing != null;
    public Task Pending => closing?.Task ?? idle?.Task ?? Task.CompletedTask;
    public event Action<string, OAuthAccountState, bool>? AccountChanged;
    public event Action? ModelsSynced;

    public void Start()
    {
        if (Stopped || subscribed) return;
        foreach (var name in new[] { ChatGptAccount.ProviderDisplayName, DeepSeekAccount.ProviderDisplayName, OpenCodeAccount.ProviderDisplayName })
            if (accounts.GetAccount(name)?.SignedIn == true) signedIn[name] = new();
        accounts.AccountStateChanged += OnAccountStateChanged;
        subscribed = true;
    }

    private void OnAccountStateChanged(string name, OAuthAccountState state) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Stopped) return;
            // A queued sign-out still ends the old login even if the UI has
            // already received a newer state. Never render an obsolete frame.
            if (!state.SignedIn) signedIn.Remove(name);
            if (accounts.GetAccount(name) is not { } account || !ReferenceEquals(account.State, state)) return;
            object? login = null;
            if (state.SignedIn && !signedIn.ContainsKey(name)) signedIn[name] = login = new();
            // Details may refresh synchronously inside AccountChanged. Capture
            // the login first so a metadata update does not cancel the fetch.
            var source = login != null ? accounts.CaptureAccountSync(name, state) : null;
            AccountChanged?.Invoke(name, state, login != null);
            if (source != null && login != null && !Stopped && signedIn.GetValueOrDefault(name) == login &&
                account.SignedIn && ReferenceEquals(accounts.GetAccount(name), account))
                _ = SyncAccountAsync(name, source, login);
        });

    private async Task SyncAccountAsync(string name, IProviderModelSync source, object login)
    {
        try
        {
            var result = await FetchAsync(name, source);
            if (Stopped || result.Models == null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!Stopped && signedIn.GetValueOrDefault(name) == login && accounts.GetAccount(name)?.SignedIn == true)
                    ModelsSynced?.Invoke();
            });
        }
        catch (OperationCanceledException) when (Stopped) { }
        catch (Exception failure)
        {
            System.Diagnostics.Trace.TraceWarning("Account model refresh failed ({0}).", failure.GetType().Name);
        }
    }

    public async Task<DesktopModelFetchResult> FetchAsync(string name, IProviderModelSync selection)
    {
        Begin();
        try
        {
            // An account sync already has a captured login. A settings selection
            // may consult a synchronous keyring before starting the HTTP request.
            return selection is IModelSelection
                ? await Task.Run(() => selection.SyncProviderModelsAsync(name, stop.Token), stop.Token)
                : await selection.SyncProviderModelsAsync(name, stop.Token);
        }
        finally { End(); }
    }

    // The desktop vault can prompt on a synchronous API. Keep the runtime alive
    // until that call actually returns, even when the page has already gone.
    internal async Task<T> ReadAsync<T>(Func<T> read)
    {
        Begin();
        try { return await Task.Run(read, stop.Token); }
        finally { End(); }
    }

    public async Task RefreshDetailsAsync(IProviderAccountStatus account)
    {
        Begin();
        try { await account.RefreshDetailsAsync(stop.Token); }
        finally { End(); }
    }

    private void Begin()
    {
        if (Stopped) throw new OperationCanceledException();
        if (active++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void End()
    {
        if (--active == 0)
        {
            var pending = idle!;
            idle = null;
            pending.TrySetResult();
        }
    }

    public void Dispose()
    {
        if (Stopped) return;
        var pending = Pending;
        closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (subscribed) accounts.AccountStateChanged -= OnAccountStateChanged;
        _ = DrainAsync(pending, closing);
    }

    private async Task DrainAsync(Task pending, TaskCompletionSource completion)
    {
        try
        {
            await Task.WhenAll(pending, stop.CancelAsync());
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { stop.Dispose(); }
    }
}
