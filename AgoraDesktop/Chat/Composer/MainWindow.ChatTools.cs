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

public partial class MainWindow
{
    private const string BuildIcon = ChatIcons.Build;

    private async Task AdvancedSettingsAsync()
    {
        if (_closingRuntime || _windowClosed || _pageDialog != null || _graph?.Runs.Any(run => run.IsLive) == true) return;
        string id = _conversationId;
        var edit = _runtime.EditGenerationParameters(id, _chatModels.Selected?.Reference);
        var dialog = new AdvancedSettingsDialog(this, edit);
        await OpenPageDialogAsync(dialog, dialog);
        if (!_closingRuntime && !_windowClosed && id == _conversationId) RefreshContextUsage();
    }

    private Button SwitchControl(string name, string label, bool initial, Func<bool,Task> save, bool fullSize = false)
    {
        return MaterialControls.Switch(name, label, initial, async next =>
        {
            try { await save(next); RefreshContextUsage(); return true; }
            catch (Exception error) { Notice(error.Message); return false; }
        }, fullSize);
    }

    private void ShowTools(object? sender, RoutedEventArgs e)
    {
        string id = _conversationId;
        var config = _configuration;
        long epoch = _selectionEpoch;
        var entries = new List<MaterialMenuItem>();
        bool ready = !ConversationSwitching && !ComposerLocked && !_loadingConversation;
        var thinking = _runtime.ReadChatThinking(id);
        void Setting(string key, string label, string icon, bool value, Action? details = null, string? summary = null, bool disabled = false, string? badge = null, bool toggleDisabled = false)
        {
            var mark = SwitchControl(key, label, value, next => _runtime.SetChatSwitchAsync(id, key, next));
            mark.IsEnabled = !disabled && !toggleDisabled;
            entries.Add(new("Chat_" + key, label, icon, details ??
                (() => mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))), ready && !disabled, KeepOpen: details is null, Trailing: mark,
                SupportingText: summary is null ? null : enabled => enabled ? summary : UiText.Get("Off"), Badge: badge));
        }
        // The webui and Android bottom bar always list the Thinking entry; a model without
        // thinking capability keeps a disabled row instead of hiding it.
        var controls = config?.ControlsFor(thinking) ?? new ModelControls(false, false, false, false, [], false);
        thinking = config?.DisplayThinking(thinking) ?? new DesktopThinkingOptions(Enabled: false);
        string effort = thinking.BudgetEnabled ? UiText.Format("%1$d tokens", thinking.BudgetTokens) :
            controls.Efforts.Length == 0 ? UiText.Get("On") : ThinkingOptionLabel(thinking.Effort);
        Action? panel = config is not null && (controls.Budget || controls.Efforts.Length > 0) ? () => ShowThinkingPanel(id, false) : null;
        // A locked switch must not disable the separate effort/budget action.
        bool locked = !controls.CanDisable && thinking.Enabled;
        Setting("thinkingEnabled", UiText.Get("Thinking"), ThinkingSettingsIcon, thinking.Enabled, panel, effort,
            disabled: !controls.Thinking || (locked && panel is null), toggleDisabled: locked);
        if (config is not null)
        {
            if (config.Protocol == ProviderProtocol.Gemini)
            {
                Setting("codeExecutionEnabled", UiText.Get("Code Execution"), InteractionCard.TerminalGeometry, _runtime.ChatSwitch(id, "codeExecutionEnabled"), badge: "Gemini");
                Setting("googleSearchEnabled", UiText.Get("Google Search"), ProviderIcons.For("Google"), _runtime.ChatSwitch(id, "googleSearchEnabled"), badge: "Gemini");
            }
            if (config.SupportsDeepSeekSearch)
            {
                if (thinking.Enabled && thinking.Effort != "none")
                    Setting("openAiWebSearchEnabled", UiText.Get("DeepSeek Search"), ProviderIcons.For("DeepSeek"), _runtime.ChatSwitch(id, "openAiWebSearchEnabled"), badge: "DeepSeek");
                else
                    entries.Add(new("Chat_DeepSeekSearch", UiText.Get("DeepSeek Search"), ProviderIcons.For("DeepSeek"), () => { }, false,
                        Trailing: SwitchControl("DeepSeekOff", UiText.Get("DeepSeek Search"), false, _ => Task.CompletedTask),
                        SupportingText: _ => UiText.Get("Enable Thinking first"), Badge: "DeepSeek"));
            }
            if (controls.ServiceTier)
                Setting("openAiServiceTierEnabled", UiText.Get("Service Tier"), ServiceTierSettingsIcon, thinking.ServiceTierEnabled,
                    () => ShowThinkingPanel(id, true), ThinkingOptionLabel(thinking.ServiceTier));
            if (config.ResponsesApi)
                Setting("openAiWebSearchEnabled", UiText.Get("OpenAI Search"), ProviderIcons.For("OpenAI"), _runtime.ChatSwitch(id, "openAiWebSearchEnabled"), badge: "OpenAI");
        }
        if (_runtime.WebSearchEnabled) Setting("webSearchEnabled", UiText.Get("Web Search"), RoundedIcons.Language, _runtime.ChatSwitch(id, "webSearchEnabled"));
        if (_runtime.ShellEnabled) Setting("shellEnabled", UiText.Get("Shell"), InteractionCard.TerminalGeometry, _runtime.ChatSwitch(id, "shellEnabled"));
        bool idle = ready && _graph?.Runs.Any(run => run.IsLive) != true;
        entries.Add(new("ChatTools", UiText.Get("Tools"), BuildIcon, () => ShowSessionTools(id), ready && config is not null));
        entries.Add(new("ComposerCompactMenu", UiText.Get("Context Compact"), "M8 19h3v3h2v-3h3l-4-4-4 4zM16 4h-3V1h-2v3H8l4 4 4-4zM4 9v2h16V9H4zM4 12h16v2H4z",
            async () => { if (CurrentPage(id, epoch)) await ConfigureCompactAsync(); }, idle && _graph is not null && config is not null));
        entries.Add(new("ComposerAdvancedMenu", UiText.Get("Advanced"), GenerationSettingsIcon, async () => await AdvancedSettingsAsync(), idle));
        OpenMessageMenu(ToolsButton, entries, above: true);
    }

    private void ShowThinkingPanel(string id, bool tier)
    {
        if (_conversationId != id || _configuration is not { } config) return;
        string title = tier ? UiText.Get("Service Tier") : UiText.Get("Thinking");
        string icon = tier ? ServiceTierSettingsIcon : ThinkingSettingsIcon;
        var visit = DetailLayer.Open(title, settings: true);
        DetailScroll.Margin = default;
        DetailContent.Margin = new Thickness(16, 16, 16, 40);
        bool advanced = !tier && config.DisplayThinking(_runtime.ReadChatThinking(id)).BudgetEnabled;
        bool Current() => id == _conversationId && visit.IsCurrent;
        void Draw(bool animateBudget = false)
        {
            if (!Current()) return;
            DetailContent.Children.Clear();
            var selected = _runtime.ReadChatThinking(id);
            var controls = config.ControlsFor(selected);
            var options = config.DisplayThinking(selected);
            bool supportsBudget = controls.Budget;
            bool budget = supportsBudget && options.BudgetEnabled;
            bool enabled = tier ? options.ServiceTierEnabled : options.Enabled;
            Control Toggle(string label, string key, string summary, bool value, bool editable)
            {
                var glyph = MaterialIcon.Create(icon, 24);
                glyph.Bind(MaterialIcon.ForegroundProperty, this.GetResourceObservable("Primary"));
                var text = new TextBlock { Text = summary, FontSize = 13, LineHeight = 19,
                    TextWrapping = TextWrapping.Wrap, LetterSpacing = .25 };
                text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                var labels = new StackPanel { Spacing = key == "thinkingBudgetEnabled" ? 4 : 2, VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock { Text = label, FontSize = 16, LineHeight = 23,
                    FontWeight = FontWeight.Medium, LetterSpacing = .5 });
                labels.Children.Add(text);
                var toggle = SwitchControl(key, label, value, async next =>
                {
                    if (!Current()) return;
                    await _runtime.SetChatSwitchAsync(id, key, next);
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
                    0, values.Length - 1, Math.Max(0, Array.IndexOf(values, current)), true, ReducedMotion,
                    v => key == "thinkingBudgetTokens" ? UiText.Format("%1$d tokens", values[(int)Math.Round(v)]) : ThinkingOptionLabel(values[(int)Math.Round(v)]),
                    async v =>
                    {
                        if (!Current()) return;
                        try
                        {
                            await _runtime.SetChatLevelAsync(id, key, values[(int)Math.Round(v)]);
                            if (id == _conversationId) RefreshContextUsage();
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
                var section = new DesktopSettingsReveal(slider, animateBudget ? !budget : budget, ReducedMotion);
                extra.Children.Add(section);
                section.SetExpanded(budget);
            }
            var reveal = new DesktopSettingsReveal(extra, advanced, ReducedMotion);
            var caption = new TextBlock { Text = advanced ? UiText.Get("Hide advanced") : UiText.Get("Advanced"), FontSize = 13,
                LineHeight = 18, FontWeight = FontWeight.Medium };
            var arrow = MaterialIcon.Create(advanced ? ChevronUpIcon : ChevronDownIcon, 18);
            var button = new MaterialButton { Name = "ThinkingAdvanced", HorizontalAlignment = HorizontalAlignment.Left,
                Height = 48, CornerRadius = new CornerRadius(20), Padding = new Thickness(12, 0), Content = new StackPanel { Orientation = Orientation.Horizontal,
                    Spacing = 4, Children = { caption, arrow } } };
            button.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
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

    private void ShowSessionTools(string id)
    {
        if (_conversationId != id || _configuration is not { } config) return;
        var visit = DetailLayer.Open(UiText.Get("Tools"));
        DetailScroll.Margin = new Thickness(0);
        DetailContent.Margin = new Thickness(12, 4, 12, 24);
        DetailStats.FontWeight = FontWeight.Medium;
        DetailTitle.FontSize = 24; DetailTitle.LineHeight = 32;
        DetailStats.IsVisible = true;
        var groups = _runtime.ChatTools(id, config);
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
                "ask_user" => ChatIcons.QuestionAnswer, "mcp" => ChatIcons.Mcp, _ => BuildIcon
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
            var reveal = new DesktopSettingsReveal(tools, false, ReducedMotion);
            var chevron = MaterialIcon.Create(ChevronDownIcon, 22);
            chevron.Bind(MaterialIcon.ForegroundProperty, this.GetResourceObservable("Muted"));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            var toggle = SwitchControl("Group_" + group.Id, group.Label, group.Enabled, async enabled =>
            {
                if (!visit.IsCurrent || id != _conversationId) return;
                await _runtime.SetChatToolGroupAsync(id, group.Id, enabled);
                if (!visit.IsCurrent || id != _conversationId) return;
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
                tokens.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
                heading.Children.Add(new TextBlock { Text = tool.Name, FontSize = 14, LineHeight = 20,
                    FontWeight = FontWeight.Medium, LetterSpacing = .25, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(tokens, 2); heading.Children.Add(tokens);
                var description = new TextBlock { Text = tool.Description, FontSize = 12, LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2,
                    IsVisible = !string.IsNullOrWhiteSpace(tool.Description) };
                description.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                var row = new MaterialButton { Name = "Tool_" + tool.Name, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 8), Content = new StackPanel { Spacing = 2, Children = { heading, description } } };
                row.Click += (_, _) => description.MaxLines = description.MaxLines == 2 ? 0 : 2;
                tools.Children.Add(row);
            }
            DetailContent.Children.Add(reveal);
        }
    }

    private ChatModelState _chatModels = new([], null, null);
    private string? _newChatModel, _presentedModel;
    private bool _selectingModel;
    private long _modelRequest;

    private void ProviderModelsChanged(string? previous, string? current)
    {
        if (_windowClosed || _closingRuntime) return;
        if (previous != null && _newChatModel == previous) _newChatModel = current;
        RefreshChatModel(_graph?.Conversation.ModelId ?? _newChatModel);
    }

    private void RefreshChatModel(string? id) => _ = LoadChatModelAsync(id);

    private async Task<bool> LoadChatModelAsync(string? id, bool menu = false)
    {
        if (_windowClosed || _closingRuntime) return false;
        long request = ++_modelRequest, epoch = _selectionEpoch;
        bool Current() => request == _modelRequest && epoch == _selectionEpoch && !_windowClosed && !_closingRuntime;
        _presentedModel = id;
        bool hadConfiguration = _configuration != null;
        ToolsButton.IsEnabled = false;
        if (!menu)
        {
            // Never offer Send with a configuration belonging to the previous selection.
            _chatModels = new([], null, null);
            UpdateCommands();
        }
        try
        {
            await _providerRestore;
            if (!Current()) return false;
            var state = await _providerSession.Sync.ReadAsync(() => _runtime.ReadChatModels(id, webSelector: true));
            if (!Current()) return false;
            _chatModels = state;
        }
        catch (Exception error)
        {
            if (!Current()) return false;
            _chatModels = new([], null, null);
            Notice(UiText.Detail(UiText.Get("Could not load models"), error.GetType().Name));
        }
        ModelSlot.ShowLabel(_chatModels.Selected?.Label ?? UiText.Get(_chatModels.Choices.Count > 0 ? "Select Model" : "No model selected"), ReducedMotion);
        ToolsButton.IsEnabled = true;
        UpdateCommands();
        RefreshContextUsage();
        if (!menu || hadConfiguration != (_configuration != null)) RefreshMountedMessageCommands();
        return Current();
    }

    private async void ShowChatModels(object? sender, RoutedEventArgs e)
    {
        if (_selectingModel || ConversationSwitching || ComposerLocked || _loadingConversation) return;
        var owner = _graph?.Conversation;
        var overlay = ActiveOverlay;
        long epoch = _selectionEpoch;
        if (!await LoadChatModelAsync(owner?.ModelId ?? _newChatModel, menu: true) ||
            _selectingModel || ConversationSwitching || ComposerLocked || _loadingConversation ||
            ActiveOverlay is { } active && active != overlay || _moreMenu != null) return;
        var names = _runtime.ReadModelNames();
        var entries = _chatModels.Choices
            .Select((choice, index) => MaterialModelChoice.MenuItem(names, choice.Reference.Prefixed, "ChatModel" + index,
                async () => await SelectChatModelAsync(epoch, owner, choice.Reference),
                selected: choice == _chatModels.Selected)).ToList();
        if (entries.Count == 0) entries.Add(new("NoChatModels", UiText.Get("No models added"), "", () => { }, false));
        OpenMessageMenu(ModelButton, entries, above: true);
    }

    private async Task SelectChatModelAsync(long epoch, StoredConversation? owner, DesktopModelReference model)
    {
        if (_windowClosed || _closingRuntime || epoch != _selectionEpoch || ConversationSwitching || ComposerLocked || _selectingModel) return;
        _selectingModel = true;
        UpdateCommands();
        try
        {
            if (owner is null)
            {
                _newChatModel = model.Prefixed;
                await LoadChatModelAsync(_newChatModel);
                return;
            }
            await _settingsWrites.RunAsync(() => _runtime.SelectConversationModelAsync(owner, model));
            if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) await ReloadAsync();
            if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) RefreshContextUsage();
        }
        catch (Exception error) { if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) Notice(error.Message); }
        finally { _selectingModel = false; if (!_closingRuntime && !_windowClosed) UpdateCommands(); }
    }

    private async Task PickSystemPromptAsync()
    {
        string conversation = _conversationId;
        await SystemPromptSelectorAsync(_runtime.ReadConversationSystemPromptId(conversation),
            selected => _runtime.SetConversationSystemPromptAsync(conversation, selected));
        RefreshContextUsage();
    }
}
