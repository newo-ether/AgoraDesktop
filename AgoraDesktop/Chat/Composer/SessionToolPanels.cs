using Agora.Storage;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Providers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.SettingsIcons;
using static AgoraDesktop.ThinkingControls;

namespace AgoraDesktop;

internal sealed record SessionToolCommands(
    Func<string, DesktopThinkingOptions> ReadChatThinking,
    Func<string, string, bool, Task> SetChatSwitchAsync,
    Func<string, string, string, Task> SetChatLevelAsync,
    Func<string, OpenAiChatConfiguration, ChatToolGroup[]> ChatTools,
    Func<string, string, bool, Task> SetChatToolGroupAsync,
    Func<string, string, bool> ChatSwitch,
    Func<bool> WebSearchEnabled, Func<bool> ShellEnabled);

internal sealed class SessionToolPanels(
    ChatDetailSheet DetailLayer, ScrollViewer DetailScroll, StackPanel DetailContent,
    TextBlock DetailStats, TextBlock DetailTitle, SessionToolCommands commands,
    Func<string> conversation, Func<OpenAiChatConfiguration?> configuration, Func<bool> reduced,
    Action RefreshContextUsage, Action<string> Notice)
{
    internal Button SwitchControl(string name, string label, bool initial, Func<bool,Task> save, bool fullSize = false)
    {
        return MaterialControls.Switch(name, label, initial, async next =>
        {
            try { await save(next); RefreshContextUsage(); return true; }
            catch (Exception error) { Notice(error.Message); return false; }
        }, fullSize);
    }

    internal void ShowThinkingPanel(string id, bool tier)
    {
        if (conversation() != id || configuration() is not { } config) return;
        string title = tier ? UiText.Get("Service Tier") : UiText.Get("Thinking");
        string icon = tier ? ServiceTierSettingsIcon : ThinkingSettingsIcon;
        var visit = DetailLayer.Open(title, settings: true);
        DetailScroll.Margin = default;
        DetailContent.Margin = new Thickness(16, 16, 16, 40);
        bool advanced = !tier && config.DisplayThinking(commands.ReadChatThinking(id)).BudgetEnabled;
        bool Current() => id == conversation() && visit.IsCurrent;
        void Draw(bool animateBudget = false)
        {
            if (!Current()) return;
            DetailContent.Children.Clear();
            var selected = commands.ReadChatThinking(id);
            var controls = config.ControlsFor(selected);
            var options = config.DisplayThinking(selected);
            bool supportsBudget = controls.Budget;
            bool budget = supportsBudget && options.BudgetEnabled;
            bool enabled = tier ? options.ServiceTierEnabled : options.Enabled;
            Control Toggle(string label, string key, string summary, bool value, bool editable)
            {
                var glyph = MaterialIcon.Create(icon, 24);
                glyph.Bind(MaterialIcon.ForegroundProperty, DetailLayer.GetResourceObservable("Primary"));
                var text = new TextBlock { Text = summary, FontSize = 13, LineHeight = 19,
                    TextWrapping = TextWrapping.Wrap, LetterSpacing = .25 };
                text.Bind(TextBlock.ForegroundProperty, DetailLayer.GetResourceObservable("Muted"));
                var labels = new StackPanel { Spacing = key == "thinkingBudgetEnabled" ? 4 : 2, VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock { Text = label, FontSize = 16, LineHeight = 23,
                    FontWeight = FontWeight.Medium, LetterSpacing = .5 });
                labels.Children.Add(text);
                var toggle = SwitchControl(key, label, value, async next =>
                {
                    if (!Current()) return;
                    await commands.SetChatSwitchAsync(id, key, next);
                    if (!Current()) return;
                    if (next && key == "thinkingBudgetEnabled") { advanced = true; visit.Expand(); }
                    Draw(key == "thinkingBudgetEnabled");
                }, fullSize: true);
                toggle.IsEnabled = editable;
                var header = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,16,52"), MinHeight = 48 };
                header.Children.Add(glyph);
                Grid.SetColumn(labels, 2); header.Children.Add(labels);
                Grid.SetColumn(toggle, 4); header.Children.Add(toggle);
                return header;
            }
            Control Levels(string key, string label, string? description, string current, string[] values, bool available)
            {
                var slider = new DesktopSettingsSlider("Panel_" + key, label, description, icon,
                    0, values.Length - 1, Math.Max(0, Array.IndexOf(values, current)), true, reduced(),
                    v => key == "thinkingBudgetTokens" ? UiText.Format("%1$d tokens", values[(int)Math.Round(v)]) : ThinkingOptionLabel(values[(int)Math.Round(v)]),
                    async v =>
                    {
                        if (!Current()) return;
                        try
                        {
                            await commands.SetChatLevelAsync(id, key, values[(int)Math.Round(v)]);
                            if (id == conversation()) RefreshContextUsage();
                        }
                        catch (Exception error) { if (Current()) Notice(error.Message); }
                    }, composer: true);
                slider.IsEnabled = available; slider.Opacity = available ? 1 : .38;
                slider.Margin = new Thickness(0, 32, 0, key == "thinkingBudgetTokens" ? 0 : 8);
                return slider;
            }
            string summary = !enabled ? UiText.Get("Off") : tier ? ThinkingOptionLabel(options.ServiceTier) :
                budget ? UiText.Format("%1$d tokens", options.BudgetTokens) : controls.Efforts.Length == 0 ? UiText.Get("On") : ThinkingOptionLabel(options.Effort);
            DetailContent.Children.Add(Toggle(title, tier ? "openAiServiceTierEnabled" : "thinkingEnabled",
                summary, enabled, tier || controls.CanDisable || !enabled));
            if (tier)
            {
                DetailContent.Children.Add(Levels("openAiServiceTier", title, UiText.Get("Controls latency and processing priority for OpenAI-protocol requests."),
                    options.ServiceTier, DesktopThinkingOptions.ServiceTiers, enabled));
                return;
            }
            if (controls.Efforts.Length > 0)
                DetailContent.Children.Add(Levels("thinkingLevel", UiText.Get("Thinking Effort"),
                    UiText.Get("Controls how thoroughly the model reasons before answering"), options.Effort,
                    controls.Efforts, enabled && !budget));
            if (!supportsBudget) return;
            var extra = new StackPanel { IsEnabled = advanced && enabled && supportsBudget,
                Opacity = enabled && supportsBudget ? 1 : .38, Margin = new Thickness(0, 8, 0, 0) };
            extra.Children.Add(Toggle(UiText.Get("Use Thinking Budget"), "thinkingBudgetEnabled",
                UiText.Get("Thinking budget uses hidden output tokens before the visible answer. Higher values can improve hard tasks but may be slower and more expensive."),
                budget, enabled && !controls.RequiredBudget));
            if (budget || animateBudget)
            {
                var slider = Levels("thinkingBudgetTokens", UiText.Get("Budget (tokens)"), null, options.BudgetTokens.ToString(),
                    DesktopThinkingOptions.BudgetPresets.Select(t => t.ToString()).ToArray(), enabled && budget);
                var section = new DesktopSettingsReveal(slider, animateBudget ? !budget : budget, reduced());
                extra.Children.Add(section);
                section.SetExpanded(budget);
            }
            var reveal = new DesktopSettingsReveal(extra, advanced, reduced());
            var caption = new TextBlock { Text = advanced ? UiText.Get("Hide advanced") : UiText.Get("Advanced"), FontSize = 13,
                LineHeight = 18, FontWeight = FontWeight.Medium };
            var arrow = MaterialIcon.Create(advanced ? ChevronUpIcon : ChevronDownIcon, 18);
            var button = new MaterialButton { Name = "ThinkingAdvanced", HorizontalAlignment = HorizontalAlignment.Left,
                Height = 48, CornerRadius = new CornerRadius(20), Padding = new Thickness(12, 0), Content = new StackPanel { Orientation = Orientation.Horizontal,
                    Spacing = 4, Children = { caption, arrow } } };
            button.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, DetailLayer.GetResourceObservable("Primary"));
            button.Click += (_, _) =>
            {
                if (!Current()) return;
                advanced = !advanced;
                extra.IsEnabled = advanced && enabled && supportsBudget;
                caption.Text = advanced ? UiText.Get("Hide advanced") : UiText.Get("Advanced");
                arrow.Data = StreamGeometry.Parse(advanced ? ChevronUpIcon : ChevronDownIcon);
                if (advanced) visit.Expand();
                reveal.SetExpanded(advanced);
            };
            DetailContent.Children.Add(button);
            DetailContent.Children.Add(reveal);
        }
        if (advanced) visit.Expand();
        Draw();
    }

    internal void ShowSessionTools(string id)
    {
        if (conversation() != id || configuration() is not { } config) return;
        var visit = DetailLayer.Open(UiText.Get("Tools"));
        DetailScroll.Margin = new Thickness(0);
        DetailContent.Margin = new Thickness(12, 4, 12, 24);
        DetailStats.FontWeight = FontWeight.Medium;
        DetailTitle.FontSize = 24; DetailTitle.LineHeight = 32;
        DetailStats.IsVisible = true;
        var groups = commands.ChatTools(id, config);
        var on = groups.Where(g => g.Enabled).Select(g => g.Id).ToHashSet();
        void Count()
        {
            var selected = groups.Where(g => on.Contains(g.Id)).SelectMany(g => g.Tools).ToArray();
            DetailStats.Text = UiText.Get("%1$d / %2$d (%3$d tokens)").Replace("%1$d", selected.Length.ToString())
                .Replace("%2$d", groups.Sum(g => g.Tools.Count).ToString()).Replace("%3$d", selected.Sum(t => t.Tokens).ToString());
        }
        Count();
        bool divider = groups.Any(g => g.Tools.Count != 0);
        foreach (var group in groups.OrderBy(g => g.Tools.Count == 0))
        {
            var icon = group.Id switch
            {
                "todo" => PlanChecklistPath, "subagent" => AgentTree, "image" => ChatIcons.Image,
                "memory" => ChatIcons.Description, "skills" => ChatIcons.Extension,
                "past_conversations" => RoundedIcons.Search, "web" => RoundedIcons.Language,
                "automation" => RoundedIcons.Repeat, "terminal" => ChatIcons.Terminal,
                "ask_user" => ChatIcons.QuestionAnswer, "mcp" => ChatIcons.Mcp, _ => ChatIcons.Build
            };
            if (group.Tools.Count == 0)
            {
                if (divider)
                {
                    divider = false;
                    var line = new Border { Height = 1, Margin = new Thickness(12, 8), Opacity = .3 };
                    line.Bind(Border.BackgroundProperty, line.GetResourceObservable("OutlineVariant"));
                    DetailContent.Children.Add(line);
                }
                var title = new TextBlock { Text = UiText.Get(group.Label), FontSize = 16, LineHeight = 24,
                    FontWeight = FontWeight.Medium, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
                title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
                var reason = new TextBlock { Text = UiText.Get(group.FeatureOff ? "Off for this session" : "No tools available"),
                    FontSize = 11, LineHeight = 15, LetterSpacing = .5, FontWeight = FontWeight.Medium,
                    MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
                reason.Bind(TextBlock.ForegroundProperty, reason.GetResourceObservable("Muted"));
                var info = new StackPanel { Spacing = 2, Children = { title, reason } };
                Grid.SetColumn(info, 2);
                DetailContent.Children.Add(new Grid { Name = "Unavailable_" + group.Id, Opacity = .6,
                    ColumnDefinitions = new("24,16,*"), Margin = new Thickness(12), IsHitTestVisible = false,
                    Children = { SettingsControls.Glyph(icon), info } });
                continue;
            }
            var tools = new StackPanel { Margin = new Thickness(40, 0, 0, 4), IsEnabled = false };
            var reveal = new DesktopSettingsReveal(tools, false, reduced());
            var chevron = MaterialIcon.Create(ChevronDownIcon, 22);
            chevron.Bind(MaterialIcon.ForegroundProperty, DetailLayer.GetResourceObservable("Muted"));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            var toggle = SwitchControl("Group_" + group.Id, group.Label, group.Enabled, async enabled =>
            {
                if (!visit.IsCurrent || id != conversation()) return;
                await commands.SetChatToolGroupAsync(id, group.Id, enabled);
                if (!visit.IsCurrent || id != conversation()) return;
                if (enabled) on.Add(group.Id); else on.Remove(group.Id);
                Count();
            }, fullSize: true);
            actions.Children.Add(toggle); actions.Children.Add(chevron);
            var header = DesktopSettingsPage.Row("Expand_" + group.Id, UiText.Get(group.Label),
                UiText.Get("%1$d tools (%2$d tokens)").Replace("%1$d", group.Tools.Count.ToString())
                    .Replace("%2$d", group.Tools.Sum(t => t.Tokens).ToString()), icon, () =>
                {
                    tools.IsEnabled = !tools.IsEnabled;
                    reveal.SetExpanded(tools.IsEnabled);
                    chevron.Data = StreamGeometry.Parse(tools.IsEnabled ? ChevronUpIcon : ChevronDownIcon);
                }, actions, tonal: false);
            header.MinHeight = 62; header.CornerRadius = new CornerRadius(24);
            header.Padding = new Thickness(12,10); header.Margin = new Thickness(0,2);
            var labels = ((Grid)header.Content!).Children.OfType<StackPanel>().First();
            labels.Spacing = 2;
            var meta = (TextBlock)labels.Children[1];
            meta.FontSize = 11; meta.LineHeight = 15; meta.LetterSpacing = .5; meta.FontWeight = FontWeight.Medium;
            DetailContent.Children.Add(header);
            foreach (var tool in group.Tools)
            {
                var tokens = new TextBlock { Text = UiText.Get("%1$d tokens").Replace("%1$d", tool.Tokens.ToString()), FontSize = 11, LineHeight = 16,
                    LetterSpacing = .5, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
                tokens.Bind(TextBlock.ForegroundProperty, DetailLayer.GetResourceObservable("Muted"));
                var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
                heading.Children.Add(new TextBlock { Text = tool.Name, FontSize = 14, LineHeight = 20,
                    FontWeight = FontWeight.Medium, LetterSpacing = .25, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(tokens, 2); heading.Children.Add(tokens);
                var description = new TextBlock { Text = tool.Description, FontSize = 12, LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2,
                    IsVisible = !string.IsNullOrWhiteSpace(tool.Description) };
                description.Bind(TextBlock.ForegroundProperty, DetailLayer.GetResourceObservable("Muted"));
                var row = new MaterialButton { Name = "Tool_" + tool.Name, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 8), Content = new StackPanel { Spacing = 2, Children = { heading, description } } };
                row.Click += (_, _) => description.MaxLines = description.MaxLines == 2 ? 0 : 2;
                tools.Children.Add(row);
            }
            DetailContent.Children.Add(reveal);
        }
    }
}
