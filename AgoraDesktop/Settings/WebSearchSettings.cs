using System;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class WebSearchSettings(WebSearchConfiguration settings, IToolSettingsHost surface, Page page)
{
    private readonly WebSearchPreferences preferences = settings.Preferences;

    public void Render()
    {
        page.Body.Children.Clear();
        Action? refresh = null;
        var enabled = SettingsChanges.Switch("WebSearchEnabled", "Enable Web Search", "Allow models to search the web via tool calling",
            RoundedIcons.Language, preferences.Enabled, surface, page, () => { surface.ToolsChanged(); refresh?.Invoke(); });
        // Compose gives this independently clickable switch a 48dp touch target.
        enabled.MinHeight = 80;
        var group = Page.Group("Web Search", enabled);
        page.Body.Children.Add(group);
        void UpdateRows()
        {
            while (group.Children.Count > 2) group.Children.RemoveAt(2);
            while (page.Body.Children.Count > 1) page.Body.Children.RemoveAt(1);
            enabled.CornerRadius = new CornerRadius(24);
            if (!preferences.Enabled.Enabled) return;
            var provider = settings.WebSearchProvider;
            var selector = Page.Row("WebSearchProvider", Get("Search Provider"), Get(WebSearchConfiguration.WebProviderName(provider)),
                RoundedIcons.Api, async () => await ChooseWebProviderAsync(provider));
            enabled.CornerRadius = new CornerRadius(24, 24, 5, 5);
            selector.Margin = new Thickness(0, 2, 0, 0);
            selector.CornerRadius = provider == "duckduckgo" ? new CornerRadius(5, 5, 24, 24) : new CornerRadius(5);
            group.Children.Add(selector);
            bool shared = provider == "deepseek" && preferences.UseDeepSeekKey.Enabled;
            if (provider == "deepseek")
            {
                ToggleButton Row(bool available)
                {
                    var toggle = SettingsChanges.Switch("UseDeepSeekKey", "Use DeepSeek API Key",
                        available ? "Reuse the key from your Provider settings" : "No API key configured.",
                        RoundedIcons.Key, preferences.UseDeepSeekKey, surface, page,
                        () => { surface.ToolsChanged(); UpdateRows(); });
                    toggle.Margin = new Thickness(0, 2, 0, 0);
                    toggle.CornerRadius = shared ? new CornerRadius(5, 5, 24, 24) : new CornerRadius(5);
                    // Disabled rows are composited through a translucent layer.
                    TextOptions.SetTextRenderingMode(toggle, TextRenderingMode.Antialias);
                    toggle.IsEnabled = available || shared;
                    return toggle;
                }
                var pending = Row(false);
                group.Children.Add(pending);
                async Task CheckKeyAsync()
                {
                    bool available = await Task.Run(settings.HasDeepSeekKey);
                    if (!surface.IsCurrent(page) || !group.Children.Contains(pending) ||
                        settings.WebSearchProvider != provider || preferences.UseDeepSeekKey.Enabled != shared) return;
                    if (available) group.Children[group.Children.IndexOf(pending)] = Row(true);
                }
                _ = CheckKeyAsync();
            }
            if (provider != "duckduckgo" && !shared)
            {
                var field = (Border)(provider == "searxng" ? WebBaseUrl() : WebProviderKey(provider));
                field.Margin = new Thickness(0, 2, 0, 0);
                field.CornerRadius = new CornerRadius(5, 5, 24, 24);
                group.Children.Add(field);
            }
            page.Body.Children.Add(Page.Group("Advanced", WebResultLimit()));
        }
        refresh = UpdateRows;
        UpdateRows();
    }

    private static TextBox WebSearchInput(string name, string value, string placeholder)
    {
        var input = Fields.Input(name, value, placeholder);
        // Compose leaves placeholder typography at bodyLarge while editing uses bodyMedium.
        input.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find("PART_Placeholder") is not TextBlock hint) return;
            hint.FontSize = 16; hint.LetterSpacing = .5; hint.Opacity = 1;
            hint.TextTrimming = TextTrimming.CharacterEllipsis;
        };
        return input;
    }

    private Control WebBaseUrl()
    {
        var previous = preferences.BaseUrl.Read();
        var url = WebSearchInput("WebSearchBaseUrl", previous?.Trim() ?? "", "https://search.example.org");
        var save = new SettingsTextSave(surface, page, url);
        url.TextChanging += (_, _) =>
        {
            string next = url.Text ?? "";
            save.Schedule(() =>
            {
                preferences.BaseUrl.Save(previous, next);
                previous = next;
            });
        };
        var hint = new TextBlock { Text = ToolStrings.Get(UiText.Language, "searxng_url_required"),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Opacity = .6 };
        hint.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        var field = Fields.Outlined(url);
        AutomationProperties.SetName(url, Get("SearXNG Base URL"));
        return Fields.Row("SearxngUrl", RoundedIcons.Link, "SearXNG Base URL",
            new StackPanel { Spacing = 6, Children = { field, hint } });
    }

    private Control WebResultLimit()
    {
        int saved = preferences.Limit.Read();
        var label = new TextBlock { Name = "WebSearchLimitValue", FontSize = 13, LineHeight = 16, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        label.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        var input = new MaterialRangeSlider(true, surface.ReducedMotion)
        {
            Name = "WebSearchLimit", Minimum = 1, Maximum = 10, Value = saved, Height = 48, Margin = new Thickness(0, 8, 0, 0)
        };
        AutomationProperties.SetName(input, Get("Max Results"));
        void Feedback() => label.Text = Get("Number of results to fetch: %1$d (1-10)").Replace("%1$d", Math.Round(input.Value).ToString());
        Feedback();
        input.ValueChanged += (_, _) => Feedback();
        void Commit()
        {
            int next = (int)Math.Round(input.Value);
            if (next == saved || !surface.IsCurrent(page) || !input.IsLoaded) return;
            try { preferences.Limit.Save(ref saved, next); surface.ToolsChanged(); }
            catch (Exception error) { input.Value = saved; surface.Notice(error.Message); }
        }
        input.BindCommit(Commit);
        return Fields.Row("WebSearchLimitField", RoundedIcons.Tune, "Max Results",
            new StackPanel { Children = { label, input } }, 4);
    }

    private Control WebProviderKey(string provider)
    {
        var (label, hint) = provider switch
        {
            "deepseek" => ("DeepSeek API key", "API key from platform.deepseek.com/api_keys"),
            "brave" => ("Brave Search API Key", "API key from brave.com/search/api/"),
            "kagi" => ("Kagi Search API Key", "API key from kagi.com/api/keys"),
            "serper" => ("Serper API Key", "API key from serper.dev"),
            "tavily" => ("Tavily API Key", "API key from tavily.com"),
            _ => ("Exa API Key (optional)", "Optional. Leave blank to use Exa's keyless public endpoint.")
        };
        var field = WebSearchInput("WebSearchApiKey", "", Get(hint));
        AutomationProperties.SetName(field, Get(label));
        var credential = new CredentialField(field, surface, page);
        credential.Bind(() => settings.OpenWebKey(provider));
        return Fields.Row("WebSearchCredential", RoundedIcons.Key, label, Fields.Outlined(field, secret: true));
    }

    private async Task ChooseWebProviderAsync(string current)
    {
        var previous = preferences.Provider.Read();
        if (!surface.IsCurrent(page) || current != settings.WebSearchProvider) return;
        var dialog = new MaterialPageDialog(Get("Select Search Provider"), surface.ReducedMotion) { PreferredWidth = 560 };
        var options = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var provider in WebSearchConfiguration.WebProviders)
        {
            string description = provider switch
            {
                "duckduckgo" => "Free, no API key. Web scraping lite.duckduckgo.com. May be unstable and trigger anti-bot protection.",
                "deepseek" => "DeepSeek's search API requires a DeepSeek API key and bills per request.",
                "brave" => "Privacy-focused search API. Free tier available.",
                "kagi" => "Premium search API with personalized results. Pay per use.",
                "serper" => "Fast Google Search API. 2,500 free queries/month.",
                "tavily" => "AI-optimized search API. Built for LLM agents.",
                "searxng" => "Self-hosted metasearch engine. Best used with your own instance.",
                _ => "Neural search with page highlights. Works without a key through Exa's public MCP endpoint."
            };
            var title = new TextBlock { Text = Get(WebSearchConfiguration.WebProviderName(provider)), FontSize = 16, LineHeight = 23, LetterSpacing = .5,
                FontWeight = provider == current ? FontWeight.Bold : FontWeight.Normal };
            var summary = new TextBlock { Text = Get(description), FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
            summary.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
            var item = new MaterialRadioButton
            {
                Name = "WebProvider_" + provider, IsChecked = current == provider, GroupName = "SearchProviders",
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 80, Padding = new Thickness(28, 16, 16, 16),
                Content = new StackPanel { Margin = new Thickness(16, 0, 0, 0), Spacing = 3, Children = { title, summary } }
            };
            item.Click += (_, _) => dialog.Dismiss(provider);
            options.Children.Add(item);
        }
        var scroll = new ScrollViewer { Content = options, MaxHeight = Math.Clamp(surface.ClientHeight - 240, 112, 480),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        SmoothScroll.Attach(scroll, () => surface.ReducedMotion);
        OverlayScrollBar.Attach(scroll, () => surface.ReducedMotion);
        dialog.Section.Children.Add(scroll);
        var cancel = dialog.AddActions("CancelWebProvider");
        var selected = await surface.ShowAsync(dialog, cancel);
        if (selected == null || !surface.IsCurrent(page) || current != settings.WebSearchProvider) return;
        try { preferences.Provider.Save(previous, selected); Render(); surface.ToolsChanged(); }
        catch (Exception e) { surface.Notice(e.Message); }
    }
}
