using System;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class WebSearchSettings(IWebSearchSettings settings, DesktopSettingsStore preferences, IToolSettingsHost surface, Page page)
{
    public void Render()
    {
        page.Body.Children.Clear();
        Action? refresh = null;
        var enabled = Page.Switch("WebSearchEnabled", "Enable Web Search", "Allow models to search the web via tool calling",
            RoundedIcons.Language, () => settings.WebSearchEnabled, () =>
            {
                try
                {
                    if (!surface.IsCurrent(page)) return;
                    var next = !settings.WebSearchEnabled;
                    preferences.Update(root => root["webSearchEnabled"] = next);
                    surface.ToolsChanged();
                    refresh?.Invoke();
                }
                catch (Exception error) { surface.Notice(error.Message); }
            });
        // Compose gives this independently clickable switch a 48dp touch target.
        enabled.MinHeight = 80;
        var group = Page.Group("Web Search", enabled);
        page.Body.Children.Add(group);
        void UpdateRows()
        {
            while (group.Children.Count > 2) group.Children.RemoveAt(2);
            while (page.Body.Children.Count > 1) page.Body.Children.RemoveAt(1);
            enabled.CornerRadius = new CornerRadius(24);
            if (!settings.WebSearchEnabled) return;
            var provider = settings.WebSearchProvider;
            var selector = Page.Row("WebSearchProvider", Get("Search Provider"), Get(DesktopRuntime.WebProviderName(provider)),
                RoundedIcons.Api, async () => await ChooseWebProviderAsync(provider));
            enabled.CornerRadius = new CornerRadius(24, 24, 5, 5);
            selector.Margin = new Thickness(0, 2, 0, 0);
            selector.CornerRadius = provider == "duckduckgo" ? new CornerRadius(5, 5, 24, 24) : new CornerRadius(5);
            group.Children.Add(selector);
            if (provider != "duckduckgo")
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
        var url = WebSearchInput("WebSearchBaseUrl", settings.WebSearchBaseUrl, "https://searx.be");
        var save = new SettingsTextSave(surface, page, url);
        url.TextChanging += (_, _) =>
        {
            string next = url.Text ?? "";
            save.Schedule(() => preferences.Update(root => root["webSearchBaseUrl"] = next));
        };
        var hint = new TextBlock { Text = Get("Public instances are often rate-limited. Self-hosting is recommended for reliable use."),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Opacity = .6 };
        hint.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        var field = Fields.Outlined(url);
        AutomationProperties.SetName(url, Get("SearXNG Base URL"));
        return Fields.Row("SearxngUrl", RoundedIcons.Link, "SearXNG Base URL",
            new StackPanel { Spacing = 6, Children = { field, hint } });
    }

    private Control WebResultLimit()
    {
        int saved = settings.WebSearchLimit;
        var label = new TextBlock { Name = "WebSearchLimitValue", FontSize = 13, LineHeight = 16, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        label.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        var input = new WebRangeSlider(true, surface.ReducedMotion)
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
            try { preferences.Update(root => root["webSearchNumResults"] = next); saved = next; surface.ToolsChanged(); }
            catch (Exception error) { input.Value = saved; surface.Notice(error.Message); }
        }
        input.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Commit(), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        input.KeyUp += (_, _) => Commit();
        input.LostFocus += (_, _) => Commit();
        return Fields.Row("WebSearchLimitField", RoundedIcons.Tune, "Max Results",
            new StackPanel { Children = { label, input } }, 4);
    }

    private Control WebProviderKey(string provider)
    {
        var (label, hint) = provider switch
        {
            "brave" => ("Brave Search API Key", "API key from brave.com/search/api/"),
            "kagi" => ("Kagi Search API Key", "API key from kagi.com/api/keys"),
            "serper" => ("Serper API Key", "API key from serper.dev"),
            "tavily" => ("Tavily API Key", "API key from tavily.com"),
            _ => ("Exa API Key (optional)", "Optional. Leave blank to use Exa's keyless public endpoint.")
        };
        string key;
        try { key = settings.ReadWebKey(provider); }
        catch (Exception e) { surface.Notice(e.Message); key = ""; }
        var field = WebSearchInput("WebSearchApiKey", key, Get(hint));
        AutomationProperties.SetName(field, Get(label));
        field.TextChanging += (_, _) =>
        {
            if (!surface.IsCurrent(page) || !field.IsLoaded || settings.WebSearchProvider != provider) return;
            try { settings.SaveWebKey(provider, field.Text ?? ""); }
            catch (Exception e) { surface.Notice(e.Message); }
        };
        return Fields.Row("WebSearchCredential", RoundedIcons.Key, label, Fields.Outlined(field, secret: true));
    }

    private async Task ChooseWebProviderAsync(string current)
    {
        if (!surface.IsCurrent(page) || current != settings.WebSearchProvider) return;
        var dialog = new WebPageDialog(Get("Select Search Provider"), surface.ReducedMotion) { PreferredWidth = 560 };
        var options = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var provider in DesktopRuntime.WebProviders)
        {
            string description = provider switch
            {
                "duckduckgo" => "Free, no API key. Web scraping lite.duckduckgo.com. May be unstable and trigger anti-bot protection.",
                "brave" => "Privacy-focused search API. Free tier available.",
                "kagi" => "Premium search API with personalized results. Pay per use.",
                "serper" => "Fast Google Search API. 2,500 free queries/month.",
                "tavily" => "AI-optimized search API. Built for LLM agents.",
                "searxng" => "Self-hosted metasearch engine. Best used with your own instance.",
                _ => "Neural search with page highlights. Works without a key through Exa's public MCP endpoint."
            };
            var title = new TextBlock { Text = Get(DesktopRuntime.WebProviderName(provider)), FontSize = 16, LineHeight = 23, LetterSpacing = .5,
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
        var cancel = MaterialControls.DialogAction("Cancel", "CancelWebProvider");
        cancel.Click += (_, _) => dialog.Dismiss();
        var scroll = new ScrollViewer { Content = options, MaxHeight = Math.Clamp(surface.ClientHeight - 240, 112, 480),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        SmoothScroll.Attach(scroll, () => surface.ReducedMotion);
        WebOverlayScrollBar.Attach(scroll, () => surface.ReducedMotion);
        dialog.Section.Children.Add(scroll);
        dialog.Footer.Children.Add(cancel);
        dialog.Section.Children.Add(dialog.Footer);
        var selected = await surface.ShowAsync(dialog, cancel);
        if (selected == null || !surface.IsCurrent(page) || current != settings.WebSearchProvider) return;
        try { preferences.Update(root => root["webSearchProvider"] = selected); Render(); surface.ToolsChanged(); }
        catch (Exception e) { surface.Notice(e.Message); }
    }
}
