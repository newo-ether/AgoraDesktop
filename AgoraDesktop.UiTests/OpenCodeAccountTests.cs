using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class OpenCodeAccountTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task OpenCodeAsync(DesktopRuntime runtime)
    {
        using var client = new HttpClient(new DeviceGrant());
        var grant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var account = new OpenCodeAccount(new MemoryOAuthCredentialStore(), client, openBrowser: _ => { },
            delay: (_, token) => grant.Task.WaitAsync(token));
        runtime.SetAccountsForTest(openCode: account);
        bool HasLabel(string label) => Lookup<StackPanel>("ProviderEditorAccountHost")?
            .GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == label) == true;
        Click("SettingsNavprovider");
        const string row = "SettingsProviderOpenCodeAccount";
        await UntilAsync(() => Lookup<Button>(row) is { IsEffectivelyVisible: true }, "OpenCode Account listed");
        Click(row);
        await UntilAsync(() => HasLabel("Sign in with an OpenCode Go subscription."), "Go account guidance");
        Click("ProviderAccountSignIn");
        await UntilAsync(() => HasLabel("Enter code TEST-1234"), "Go browser code displayed");
        var previousCancel = Find<Button>("ProviderAccountCancel");
        Click("ProviderAccountCancel");
        await UntilAsync(() => HasLabel("Not signed in"), "Cancel returns to sign-in");
        Click("ProviderAccountSignIn");
        await UntilAsync(() => HasLabel("Enter code TEST-1234"), "Can retry a cancelled grant");
        previousCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(account.State.Busy && !previousCancel.IsLoaded, "A retired cancel action cannot cancel the replacement grant");
        grant.SetResult();
        await UntilAsync(() => HasLabel("OpenCode Go") && provider.GoCatalogRequests == 1, "Go sign-in fetches the catalog");
        var previousExit = Find<Button>("ProviderAccountSignOut");
        Click("ProviderAccountSignOut");
        await UntilAsync(() => HasLabel("Not signed in") && !account.State.SignedIn, "Go sign-out clears the account");
        Click("ProviderAccountSignIn");
        await UntilAsync(() => HasLabel("OpenCode Go") && provider.GoCatalogRequests == 2, "Signing in again fetches the current catalog once");
        previousExit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(account.State.SignedIn && !previousExit.IsLoaded, "An old sign-out button cannot revoke a later login");
        Click("ProviderAccountSignOut");
        await UntilAsync(() => HasLabel("Not signed in") && !account.SignedIn, "An explicit sign-out still clears the new login");
    }

    private sealed class DeviceGrant : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = request.RequestUri?.AbsolutePath switch
            {
                "/console/auth/device/code" => """
                    {"device_code":"fixture","user_code":"TEST-1234","verification_uri_complete":"/console/device","expires_in":600}
                    """,
                "/console/auth/device/token" => """{"access_token":"fixture","refresh_token":"fixture","expires_in":3600}""",
                "/console/auth/oauth/revoke" => "{}",
                _ => throw new InvalidOperationException("Unexpected OAuth request")
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(response) });
        }
    }
}
