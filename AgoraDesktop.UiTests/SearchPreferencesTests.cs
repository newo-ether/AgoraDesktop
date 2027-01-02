using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class SearchPreferencesTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task SearchPreferencesAsync(DesktopRuntime runtime)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        var original = runtime.ReadProxySettings();
        string originalProvider = runtime.WebSearchProvider, originalBase = runtime.WebSearchBaseUrl;
        bool originalEnabled = runtime.WebSearchEnabled;
        runtime.Settings.Update(root =>
        {
            root["webSearchEnabled"] = true;
            root["webSearchProvider"] = "searxng";
        });
        Click("SettingsNavwebsearch");
        await UntilAsync(() => Lookup<TextBox>("WebSearchBaseUrl") is { IsLoaded: true } && Ready(), "SearXNG address mounted");
        async Task Choose(string id)
        {
            Click("WebSearchProvider");
            await UntilAsync(() => Lookup<Button>("WebProvider_" + id) is { IsLoaded: true }, "Provider choice " + id);
            Click("WebProvider_" + id);
            await UntilAsync(() => runtime.WebSearchProvider == id && Lookup<Button>("WebProvider_" + id) == null,
                "Web search switched to " + id);
        }
        async Task CaptureAsync(string state)
        {
            if (Environment.GetEnvironmentVariable("AGORA_VOICE_SCREEN_DIR") is not { } directory) return;
            await Task.Delay(350);
            var group = (Control)Find<Button>("UseDeepSeekKey").Parent!;
            using var shot = new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(group.Bounds.Size, 1));
            shot.Render(group);
            shot.Save(Path.Combine(directory, $"deepseek-{state}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        await Choose("deepseek");
        await UntilAsync(() => Lookup<Button>("UseDeepSeekKey") is { IsLoaded: true, IsEnabled: false } &&
            Lookup<TextBox>("WebSearchApiKey") is { IsEnabled: true }, "Missing provider key blocks opt-in");
        await CaptureAsync("missing");
        var unavailable = Find<Button>("UseDeepSeekKey");
        var indicator = unavailable.GetVisualDescendants().OfType<MaterialSwitch>().Single();
        Check(unavailable.Opacity == 1 && !indicator.IsEffectivelyEnabled && !indicator.IsChecked,
            "Missing DeepSeek key keeps the row opaque and the switch disabled");
        unavailable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!runtime.Settings.WebSearch.UseDeepSeekKey.Enabled && !indicator.IsChecked,
            "Activating the unavailable row cannot enable key reuse");
        Find<TextBox>("WebSearchApiKey").Text = "standalone-fixture";
        await UntilAsync(() => runtime.ReadWebKey("deepseek") == "standalone-fixture", "Dedicated credential saved");
        runtime.SetProviderKey("DeepSeek", "model-fixture");
        await Choose("searxng");
        await Choose("deepseek");
        await UntilAsync(() => Lookup<Button>("UseDeepSeekKey") is { IsLoaded: true, IsEnabled: true }, "Reuse available");
        Click("UseDeepSeekKey");
        await UntilAsync(() => Lookup<TextBox>("WebSearchApiKey") == null &&
            runtime.Settings.WebSearch.UseDeepSeekKey.Enabled, "Reuse hides dedicated field");
        await CaptureAsync("reuse");
        runtime.SetProviderKey("DeepSeek", null);
        await Choose("searxng");
        await Choose("deepseek");
        await UntilAsync(() => Lookup<Button>("UseDeepSeekKey") is { IsLoaded: true, IsEnabled: true } &&
            Lookup<TextBox>("WebSearchApiKey") == null, "Missing shared key still allows opt-out");
        Click("UseDeepSeekKey");
        await UntilAsync(() => Lookup<TextBox>("WebSearchApiKey") is { IsLoaded: true, Text: "" } &&
            runtime.ReadWebKey("deepseek") == "standalone-fixture", "Independent credential survives reuse");
        await CaptureAsync("separate");
        await Choose("searxng");
        await UntilAsync(() => Lookup<TextBox>("WebSearchBaseUrl") is { IsLoaded: true }, "SearXNG restored");
        var address = Find<TextBox>("WebSearchBaseUrl");
        var oldToggle = Find<Button>("WebSearchEnabled");
        address.Text = "https://old.invalid";
        address.Text = "https://new.invalid/搜索";
        Click("SettingsNavsearch");
        await UntilAsync(() => !address.IsLoaded && Lookup<Button>("AccessPastConversations") is { IsLoaded: true } && Ready(),
            "Conversation search replaces the web search fields");
        Check(runtime.WebSearchBaseUrl == "https://new.invalid/搜索", "Leaving web search commits the last address without waiting for a timer");
        address.Text = "https://detached.invalid";
        oldToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var access = Find<Button>("AccessPastConversations");
        bool before = runtime.AccessPastConversations;
        Click("AccessPastConversations");
        await UntilAsync(() => runtime.AccessPastConversations != before, "History access changes independently of web search");
        Click("AccessPastConversations");
        await UntilAsync(() => runtime.AccessPastConversations == before, "History access restored");
        runtime.Settings.Update(root => root["accessPastConversations"] = !before);
        access.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(runtime.AccessPastConversations == !before, "Clicking a stale switch never reverses the other writer's matching change");
        Click("AccessPastConversations");
        await UntilAsync(() => runtime.AccessPastConversations == before, "The next click uses the refreshed history permission");

        runtime.ConfigureProxy(original with { Enabled = true, Host = "proxy.invalid", Username = "fixture" });
        Click("SettingsNavproxy");
        await UntilAsync(() => Lookup<TextBox>("ProxyPassword") is { IsLoaded: true } && Ready(), "Proxy credentials mounted");
        access.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var password = Find<TextBox>("ProxyPassword");
        var host = Find<TextBox>("ProxyHost");
        password.Text = "fixture-a";
        host.Text = "other.invalid";
        Check(password.Text == "", "Changing proxy scope clears the previous password field");
        password.Text = "fixture-b";
        Click("ProxyEnabled");
        await UntilAsync(() => !password.IsLoaded, "Disabled proxy disposes its credential fields");
        Click("ProxyEnabled");
        await UntilAsync(() => Lookup<TextBox>("ProxyPassword") is { IsLoaded: true, Text: "", PlaceholderText: "••••••••" },
            "Proxy credential is restored as a placeholder for the matching endpoint");
        var reopened = Find<TextBox>("ProxyPassword");
        Click("ProxyPasswordVisibility");
        Check(reopened.PasswordChar == '\0' && reopened.Text == "fixture-b", "Explicit reveal reads the matching endpoint's password");
        var newHost = Find<TextBox>("ProxyHost");
        newHost.Text = "proxy.invalid";
        Check(reopened.PasswordChar == '\u2022' && reopened.Text == "", "A different account always starts hidden");
        Click("ProxyPasswordVisibility");
        Check(reopened.Text == "fixture-a", "Explicit reveal reloads only the newly selected password");
        newHost.Text = "other.invalid";
        password.Text = "obsolete";
        host.Text = "obsolete.invalid";
        var saved = runtime.ReadProxySettings();
        Check(saved.Host == "other.invalid" && runtime.ReadProxyPassword(saved) == "fixture-b",
            "Detached proxy fields cannot change a re-enabled endpoint or password");
        runtime.ConfigureProxy(saved with { Bypass = "changed.invalid" });
        newHost.Text = "stale.invalid";
        await UntilAsync(() => !newHost.IsLoaded && Lookup<TextBox>("ProxyHost") is { IsLoaded: true, Text: "other.invalid" },
            "A conflicting address edit rolls back the fields to the active configuration");
        Check(runtime.ReadProxySettings().Bypass == "changed.invalid" && !reopened.IsLoaded,
            "A stale proxy form cannot revert a concurrently updated bypass rule");
        Check(runtime.WebSearchBaseUrl == "https://new.invalid/搜索" && runtime.WebSearchEnabled && runtime.AccessPastConversations == before,
            "Detached search fields and switches cannot overwrite subsequent preferences");
        runtime.ConfigureProxy(original);
        Click("SettingsNavwebsearch");
        await UntilAsync(() => Lookup<TextBox>("WebSearchBaseUrl") is { IsLoaded: true } && Ready(), "Search address mounted for close");
        var closing = Find<TextBox>("WebSearchBaseUrl");
        closing.Text = "https://before-close.invalid/保存";
        Click("SettingsNavBack");
        closing.Text = "https://after-close.invalid";
        await UntilAsync(() => !closing.IsLoaded && Lookup<DesktopSettingsShell>("SettingsShell") == null,
            "Closing settings releases the search editor");
        Check(runtime.WebSearchBaseUrl == "https://before-close.invalid/保存",
            "Closing flushes the accepted edit and rejects text changes during the exit animation");
        runtime.Settings.Update(root =>
        {
            root["webSearchEnabled"] = originalEnabled;
            root["webSearchProvider"] = originalProvider;
            root["webSearchBaseUrl"] = originalBase;
        });
        Click("SettingsButton");
        await UntilAsync(() => Lookup<Button>("SettingsNavvoice") is { IsEffectivelyVisible: true } && Ready(),
            "Settings can be reopened after the final editor has closed");
    }
}
