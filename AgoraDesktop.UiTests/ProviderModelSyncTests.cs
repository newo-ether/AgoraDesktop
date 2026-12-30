using Agora.Execution;
using Avalonia.Threading;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class ProviderModelSyncTests
{
    private sealed class AccountDetailsFixture : IProviderAccountStatus
    {
        public string ProviderName => "fixture";
        public bool SignedIn => State.SignedIn;
        public OAuthAccountState State { get; set; } = new(true);
        public IReadOnlyList<AccountDetailKind> DetailKinds => [];
        public CancellationToken Stop { get; private set; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RefreshDetailsAsync(CancellationToken cancellationToken = default)
        {
            Stop = cancellationToken;
            return Release.Task;
        }
    }

    private sealed class ModelSyncFixture : IProviderAccounts, IProviderModelSync
    {
        public event Action<string, OAuthAccountState>? AccountStateChanged;
        public bool Listening => AccountStateChanged != null;
        private readonly AccountDetailsFixture account = new() { State = new(false) };
        public void Send(bool signedIn, string? label = null)
        {
            if (account.SignedIn != signedIn || account.State.Account != label) account.State = new(signedIn, label);
            AccountStateChanged?.Invoke("fixture", account.State);
        }
        public IProviderAccountStatus? GetAccount(string providerName) => providerName == "fixture" ? account : null;
        public void StartAccountSignIn(string providerName) => throw new NotSupportedException();
        public void StartAccountSignOut(string providerName) => throw new NotSupportedException();
        public void CancelAccountAction(string providerName) => throw new NotSupportedException();
        public readonly List<(CancellationToken Token, TaskCompletionSource<DesktopModelFetchResult> Gate)> Requests = [];

        public IProviderModelSync CaptureAccountSync(string name, OAuthAccountState expected)
        {
            Check(ReferenceEquals(account.State, expected), "Auto sync authorizes the current sign-in event");
            return this;
        }

        public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken)
        {
            var gate = new TaskCompletionSource<DesktopModelFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Add((cancellationToken, gate));
            return gate.Task;
        }
    }

    internal static async Task CheckProviderSyncAsync()
    {
        var fixture = new ModelSyncFixture();
        using var owner = new ProviderModelSync(fixture);
        int events = 0, renders = 0;
        int signIns = 0;
        owner.AccountChanged += (_, _, entering) => { events++; if (entering) signIns++; };
        owner.ModelsSynced += () => renders++;
        owner.Start();
        owner.Start();
        await Task.Run(() => { fixture.Send(true); fixture.Send(true); });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(events == 2 && fixture.Requests.Count == 1, "Only the sign-in edge starts an account model fetch");
        fixture.Requests[0].Gate.SetResult(new(["fixture"], null));
        await owner.Pending.WaitAsync(Limit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(renders == 1, "Successful account sync refreshes the active model page once");

        fixture.Send(false);
        fixture.Send(true, "replacement");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(events == 3 && signIns == 2 && fixture.Requests.Count == 2,
            "A queued sign-out retires the previous login without rendering stale account details");
        var manual = owner.FetchAsync("manual", fixture);
        var account = new AccountDetailsFixture();
        var details = owner.RefreshDetailsAsync(account);
        var pending = owner.Pending;
        fixture.Send(false);
        owner.Dispose();
        owner.Dispose();
        var drain = owner.Pending;
        Check(account.Stop.IsCancellationRequested && !drain.IsCompleted,
            "Account details receive shutdown cancellation and retain the runtime until completion");
        Check(!fixture.Listening && !pending.IsCompleted && fixture.Requests.Count == 3 &&
            fixture.Requests.Skip(1).All(request => request.Token.IsCancellationRequested),
            "Exit detaches account events and cancels both manual and account fetches");
        fixture.Requests[2].Gate.SetResult(new([], null));
        await manual.WaitAsync(Limit);
        Check(!pending.IsCompleted, "Shutdown still waits for the account fetch after the manual fetch finishes");
        fixture.Requests[1].Gate.SetResult(new([], null));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(!pending.IsCompleted && !drain.IsCompleted, "Both barriers still wait for the account details request");
        account.Release.SetResult();
        await Task.WhenAll(pending, drain, details).WaitAsync(Limit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(events == 3 && renders == 1 && owner.Pending.IsCompletedSuccessfully,
            "Queued account events and late successes cannot render after exit");

        var queued = new ModelSyncFixture();
        using var next = new ProviderModelSync(queued);
        var labels = new List<string?>();
        int completed = 0;
        next.AccountChanged += (_, state, _) => labels.Add(state.Account);
        next.ModelsSynced += () => completed++;
        next.Start();
        queued.Send(true, "first");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        queued.Send(false);
        queued.Send(true, "intermediate");
        queued.Send(false);
        queued.Send(true, "latest");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(labels.SequenceEqual(["first", "latest"]) && queued.Requests.Count == 2,
            "A superseded login neither renders nor starts a catalog request");
        queued.Requests[0].Gate.SetResult(new(["obsolete"], null));
        queued.Requests[1].Gate.SetResult(new(["current"], null));
        await next.Pending.WaitAsync(Limit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(completed == 1, "Only the latest sign-in can publish its delayed catalog refresh");
    }
}
