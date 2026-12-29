using System.Globalization;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    internal static async Task CheckLanguagesAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var prior = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var (tag, code, title) in new[] { ("pl-PL", "pl", "Ustawienia"), ("de-DE", "de", "Einstellungen") })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(tag);
                UiText.InitializeLanguage();
                Check(UiText.Selection == "system" && UiText.Language == code && UiText.Get("Settings") == title,
                    $"System language {tag} resolves before a settings database is opened");
                Check(UiText.DocumentationPrefix == code + "/", $"Manual follows {tag}");
            }
            foreach (var (tag, prefix) in new[] { ("vi-VN", "vi/"), ("pt-PT", "pt-BR/"),
                ("zh-Hant-HK", "zh-Hant/"), ("zh-Hans-HK", "zh/"), ("en-US", ""), ("nl-NL", "") })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(tag);
                UiText.InitializeLanguage();
                Check(UiText.DocumentationPrefix == prefix, $"Manual follows {tag}");
            }
            CultureInfo.CurrentUICulture = prior;
            foreach (var (code, _) in UiText.Languages.Where(option => option.Code != "system"))
            {
                UiText.InitializeLanguage(code);
                Check(UiText.ProviderSummary(new(ProviderState.SignedIn, "Settings")) == "Settings" &&
                    UiText.ProviderSummary(new(ProviderState.Address, "Settings")) == "Settings",
                    $"Provider values matching a translation key stay literal in {code}");
                var unavailable = UiText.ProviderSummary(new(ProviderState.CredentialsUnavailable));
                Check(!string.IsNullOrWhiteSpace(unavailable) &&
                    (code == "en" || unavailable != "Credential store unavailable"), $"Credential warning in {code}");
                Check(UiText.Language == code && UiText.DocumentationPrefix == (code == "en" ? "" : code + "/"),
                    $"Interface, tool cards and help agree for {code}");
            }
            UiText.InitializeLanguage("en");
            CheckCatalog();
            Check(UiText.Languages.Count(pair => pair.Code == "pl" && pair.Label == "Polski") == 1,
                "One native Polish option");
            Check(ProviderProtocolNames.Label(ProviderProtocol.OpenAiResponses) == "OpenAI Responses" &&
                ProviderProtocolNames.Label(ProviderProtocol.Anthropic) == "Anthropic", "Protocol badge names");
            foreach (int width in new[] { 1280, 480 })
            {
                await LanguageWindowAsync(desktop, width, "pl", "Dostawcy");
                await LanguageWindowAsync(desktop, width, "de", "Anbieter");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = prior;
            UiText.InitializeLanguage("en");
        }
    }

    private static async Task LanguageWindowAsync(IClassicDesktopStyleApplicationLifetime desktop, int width,
        string code, string providers)
    {
        var directory = Directory.CreateTempSubdirectory("Agora-Languages-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var paths = new DesktopDataPaths(directory.FullName);
            await using (var runtime = new DesktopRuntime(paths, client))
            {
                runtime.Settings.Update(settings =>
                {
                    settings["appLanguage"] = "en";
                    settings["desktopAutoUpdateCheck"] = false;
                    settings["themeMode"] = width < 840 ? "DARK" : "LIGHT";
                });
                runtime.SaveProvider(new("Example", ProviderProtocol.Anthropic, "https://example.invalid", false, ["demo"]));
                var app = new MainWindow(runtime, new RecordingAlerts())
                    { Width = width, MinWidth = width, Height = SettingsTestHeight(width) };
                desktop.MainWindow = app;
                app.Show();
                try
                {
                    await new WindowTests(app, provider).SelectLanguageAsync(runtime, width < 840, code, providers);
                }
                finally { app.Close(); }
            }
            await using var reopened = new DesktopRuntime(paths);
            UiText.Initialize(reopened);
            Check(UiText.Selection == code && UiText.Get("Providers") == providers &&
                UiText.DocumentationPrefix == code + "/", $"Language {code} persists after restart");
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task SelectLanguageAsync(DesktopRuntime runtime, bool narrow, string code, string providers)
    {
        await UntilAsync(() => Lookup<Button>("SettingsButton") is { IsEffectivelyVisible: true }, "settings button");
        Click("SettingsButton");
        string nav = narrow ? "SettingsHome" : "SettingsNav";
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        await UntilAsync(() => Ready() && Lookup<Button>(nav + "language") is { IsEffectivelyVisible: true }, "language entry");
        Click(nav + "language");
        string choice = "LanguageChoice_" + code;
        await UntilAsync(() => Ready() && Lookup<RadioButton>(choice) is { IsLoaded: true }, "language choices");
        var option = Find<RadioButton>(choice);
        var stale = Find<RadioButton>("LanguageChoice_en");
        option.BringIntoView();
        Click(choice);
        await UntilAsync(() => Ready() && Lookup<RadioButton>(choice) is { IsChecked: true } current &&
            !ReferenceEquals(option, current), "selected language shown after the settings page rebuilds");
        Check(runtime.Settings.Read().Element.GetProperty("appLanguage").GetString() == code &&
            UiText.Get("Providers") == providers, $"Changing to {code} applies immediately");
        stale.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(runtime.Settings.Read().Element.GetProperty("appLanguage").GetString() == code && UiText.Selection == code,
            "A detached language choice cannot replace the new locale or rebuild the current settings page");
        await Snapshot("languages-" + code);
        if (narrow) Click("SettingsBack");
        await UntilAsync(() => Ready() && Lookup<Button>(nav + "provider") is { IsEffectivelyVisible: true }, "providers entry");
        Click(nav + "provider");
        const string row = "SettingsProviderExample";
        await UntilAsync(() => Ready() && Lookup<Button>(row) is { IsLoaded: true, Bounds.Height: > 0 }, "custom provider row");
        var custom = Find<Button>(row);
        custom.BringIntoView();
        var labels = custom.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
        Check(labels.Contains("Anthropic") && labels.Contains("Example") &&
            runtime.ReadProviders().Any(p => p.Name == "Example" && p.Protocol == ProviderProtocol.Anthropic),
            "The Anthropic badge preserves the user name and protocol");
        Check(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == providers),
            $"Localized provider heading in {code}");
        await Snapshot("providers-" + code);
    }
}
