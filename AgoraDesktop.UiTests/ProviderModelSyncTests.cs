using Agora.Execution;
using Avalonia.Threading;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private sealed class ModelSyncFixture : IProviderAccounts, IProviderModelSync
    {
        public event Action<string, OAuthAccountState>? AccountStateChanged;
        public bool Listening => AccountStateChanged != null;
        public void Send(bool signedIn) => AccountStateChanged?.Invoke("fixture", new(signedIn));
        public IOAuthAccount? GetAccount(string providerName) => null;
        public void StartAccountSignIn(string providerName) => throw new NotSupportedException();
        public void StartAccountSignOut(string providerName) => throw new NotSupportedException();
        public void CancelAccountAction(string providerName) => throw new NotSupportedException();
        public readonly List<(CancellationToken Token, TaskCompletionSource<DesktopModelFetchResult> Gate)> Requests = [];

        public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken)
        {
            var gate = new TaskCompletionSource<DesktopModelFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Add((cancellationToken, gate));
            return gate.Task;
        }
    }

    private static async Task CheckProviderSyncAsync()
    {
        var fixture = new ModelSyncFixture();
        using var owner = new ProviderModelSync(fixture, fixture);
        int events = 0, renders = 0;
        owner.AccountChanged += (_, _) => events++;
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
        fixture.Send(true);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var manual = owner.FetchAsync("manual");
        var pending = owner.Pending;
        fixture.Send(false);
        owner.Dispose();
        Check(!fixture.Listening && !pending.IsCompleted && fixture.Requests.Count == 3 &&
            fixture.Requests.Skip(1).All(request => request.Token.IsCancellationRequested),
            "Exit detaches account events and cancels both manual and account fetches");
        fixture.Requests[2].Gate.SetResult(new([], null));
        await manual.WaitAsync(Limit);
        Check(!pending.IsCompleted, "Shutdown still waits for the account fetch after the manual fetch finishes");
        fixture.Requests[1].Gate.SetResult(new([], null));
        await pending.WaitAsync(Limit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(events == 4 && renders == 1 && owner.Pending.IsCompletedSuccessfully,
            "Queued account events and late successes cannot render after exit");
    }
}
