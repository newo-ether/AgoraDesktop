using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderWebSearch(Page page)
    {
        page.Body.Children.Clear();
        var rows = new List<Control> {
            Page.Switch("WebSearchEnabled", "Enable Web Search", "Allow models to search the web via tool calling",
                RoundedIcons.Language, () => _runtime.WebSearchEnabled, () =>
                {
                    bool next = !_runtime.WebSearchEnabled;
                    try { _runtime.Settings.Update(root => root["webSearchEnabled"] = next); RefreshContextUsage(); }
                    catch (Exception error) { Notice(error.Message); }
                    RenderWebSearch(page);
                })
        };
        if (_runtime.WebSearchEnabled)
        {
            var provider = _runtime.WebSearchProvider;
            rows.Add(Page.Row("WebSearchProvider", "Search Provider", DesktopRuntime.WebProviderName(provider),
                RoundedIcons.Api, async () => await ChooseWebProviderAsync(page, provider)));
            if (provider == "searxng")
            {
                var url = ManagementInput("WebSearchBaseUrl", _runtime.WebSearchBaseUrl);
                url.PlaceholderText = "https://searx.be";
                url.TextChanging += (_, _) =>
                {
                    try { _runtime.Settings.Update(root => root["webSearchBaseUrl"] = url.Text ?? ""); }
                    catch (Exception e) { Notice(e.Message); }
                };
                var hint = new TextBlock { Text = Get("Public instances are often rate-limited. Self-hosting is recommended for reliable use."),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 16 };
                hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                rows.Add(Page.IconFieldRow("SearxngUrl", RoundedIcons.Link, Get("SearXNG Base URL"),
                    new StackPanel { Spacing = 6, Children = { url, hint } }));
            }
            else if (provider != "duckduckgo") rows.Add(WebProviderKey(provider));
        }
        page.Body.Children.Add(Page.Group("Web Search", rows.ToArray()));
        if (!_runtime.WebSearchEnabled) return;
        var limit = _runtime.WebSearchLimit;
        var slider = new DesktopSettingsSlider("WebSearchLimit", "Max Results", null, RoundedIcons.Tune,
            1, 10, limit, true, ReducedMotion, v => Math.Round(v).ToString(), v =>
            {
                try { _runtime.Settings.Update(root => root["webSearchNumResults"] = (int)Math.Round(v)); RefreshContextUsage(); }
                catch (Exception error) { Notice(error.Message); RenderWebSearch(page); }
            });
        page.Body.Children.Add(Page.Group("Advanced", slider));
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
        try { key = _runtime.ReadWebKey(provider); }
        catch (Exception e) { Notice(e.Message); key = ""; }
        var field = ManagementInput("WebSearchApiKey", key, secret: true);
        field.PlaceholderText = Get(hint);
        field.PasswordChar = '\u2022';
        field.TextChanging += (_, _) =>
        {
            try { _runtime.SaveWebKey(provider, field.Text ?? ""); }
            catch (Exception e) { Notice(e.Message); }
        };
        var glyph = new WebIcon { Data = StreamGeometry.Parse(RoundedIcons.Visibility), Width = 24, Height = 24 };
        var eye = new Button { Width = 40, Height = 40, Content = glyph, Classes = { "preview", "icon" } };
        AutomationProperties.SetName(eye, Get("Show API key"));
        eye.Click += (_, _) =>
        {
            bool show = field.PasswordChar != '\0';
            field.PasswordChar = show ? '\0' : '\u2022';
            glyph.Data = StreamGeometry.Parse(show ? RoundedIcons.VisibilityOff : RoundedIcons.Visibility);
            AutomationProperties.SetName(eye, Get(show ? "Hide API key" : "Show API key"));
        };
        var box = new Grid { ColumnDefinitions = new ColumnDefinitions("*,46"), MinHeight = 56 };
        field.MinHeight = 0;
        Grid.SetColumn(eye, 1);
        box.Children.Add(field);
        box.Children.Add(eye);
        return Page.IconFieldRow("WebSearchCredential", RoundedIcons.Key, Get(label), new WebOutlinedField("", box));
    }

    private async Task ChooseWebProviderAsync(Page page, string current)
    {
        var dialog = new WebPageDialog(Get("Select Search Provider"), ReducedMotion);
        var options = new StackPanel();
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
            var title = new TextBlock { Text = DesktopRuntime.WebProviderName(provider), FontSize = 16, LineHeight = 24,
                FontWeight = provider == current ? FontWeight.Bold : FontWeight.Normal };
            var summary = new TextBlock { Text = Get(description), FontSize = 14, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            summary.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
            var item = new RadioButton
            {
                Name = "WebProvider_" + provider, IsChecked = current == provider, GroupName = "SearchProviders",
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Classes = { "interactionChoice" }, MinHeight = 64, Padding = new Thickness(8),
                Content = new StackPanel { Children = { title, summary } }
            };
            item.Click += (_, _) => dialog.Dismiss(provider);
            options.Children.Add(item);
        }
        var cancel = PageDialogAction("Cancel", "CancelWebProvider");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, ClientSize.Height - 280) });
        dialog.Footer.Children.Add(cancel);
        dialog.Section.Children.Add(dialog.Footer);
        var selected = await OpenPageDialogAsync(dialog, options.Children.OfType<RadioButton>().First(r => r.IsChecked == true));
        if (selected == null || !ReferenceEquals(page, _settingsPage)) return;
        try { _runtime.Settings.Update(root => root["webSearchProvider"] = selected); RenderWebSearch(page); RefreshContextUsage(); }
        catch (Exception e) { Notice(e.Message); }
    }
}
