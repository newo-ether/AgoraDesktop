using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Threading;

namespace AgoraDesktop;

// Account notifications can arrive off-thread. The subscription, sign-in edges,
// manual fetches and shutdown barrier are all owned by the UI thread.
internal sealed class ProviderModelSync(IProviderAccounts accounts, IProviderModelSync source) : IDisposable
{
    private readonly Dictionary<string, bool> signedIn = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private int active;
    private TaskCompletionSource? idle;
    private TaskCompletionSource? closing;
    private bool subscribed;
    public IProviderAccounts Accounts => accounts;
    public bool Stopped => closing != null;
    public Task Pending => closing?.Task ?? idle?.Task ?? Task.CompletedTask;
    public event Action<string, OAuthAccountState>? AccountChanged;
    public event Action? ModelsSynced;

    public void Start()
    {
        if (Stopped || subscribed) return;
        foreach (var name in new[] { ChatGptAccount.ProviderDisplayName, DeepSeekAccount.ProviderDisplayName, OpenCodeAccount.ProviderDisplayName })
            signedIn[name] = accounts.GetAccount(name)?.SignedIn == true;
        accounts.AccountStateChanged += OnAccountStateChanged;
        subscribed = true;
    }

    private void OnAccountStateChanged(string name, OAuthAccountState state) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Stopped) return;
            bool before = signedIn.GetValueOrDefault(name);
            signedIn[name] = state.SignedIn;
            AccountChanged?.Invoke(name, state);
            if (!before && state.SignedIn && !Stopped) _ = SyncAccountAsync(name);
        });

    private async Task SyncAccountAsync(string name)
    {
        try
        {
            await FetchAsync(name);
            if (!Stopped) Dispatcher.UIThread.Post(() => { if (!Stopped) ModelsSynced?.Invoke(); });
        }
        catch (OperationCanceledException) when (Stopped) { }
        catch (Exception failure)
        {
            System.Diagnostics.Trace.TraceWarning("Account model refresh failed ({0}).", failure.GetType().Name);
        }
    }

    public async Task<DesktopModelFetchResult> FetchAsync(string name)
    {
        Begin();
        try { return await source.SyncProviderModelsAsync(name, stop.Token); }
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
