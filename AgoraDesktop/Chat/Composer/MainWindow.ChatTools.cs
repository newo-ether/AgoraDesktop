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
        var edit = _runtime.EditGenerationParameters(id, _models.State.Selected?.Reference);
        var dialog = new AdvancedSettingsDialog(this, edit);
        await OpenPageDialogAsync(dialog, dialog);
        if (!_closingRuntime && !_windowClosed && id == _conversationId) RefreshContextUsage();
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
            var mark = _toolPanels.SwitchControl(key, label, value, next => _runtime.SetChatSwitchAsync(id, key, next));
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
        Action? panel = config is not null && (controls.Budget || controls.Efforts.Length > 0) ? () => _toolPanels.ShowThinkingPanel(id, false) : null;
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
                        Trailing: _toolPanels.SwitchControl("DeepSeekOff", UiText.Get("DeepSeek Search"), false, _ => Task.CompletedTask),
                        SupportingText: _ => UiText.Get("Enable Thinking first"), Badge: "DeepSeek"));
            }
            if (controls.ServiceTier)
                Setting("openAiServiceTierEnabled", UiText.Get("Service Tier"), ServiceTierSettingsIcon, thinking.ServiceTierEnabled,
                    () => _toolPanels.ShowThinkingPanel(id, true), ThinkingOptionLabel(thinking.ServiceTier));
            if (config.ResponsesApi)
                Setting("openAiWebSearchEnabled", UiText.Get("OpenAI Search"), ProviderIcons.For("OpenAI"), _runtime.ChatSwitch(id, "openAiWebSearchEnabled"), badge: "OpenAI");
        }
        if (_runtime.WebSearchEnabled) Setting("webSearchEnabled", UiText.Get("Web Search"), RoundedIcons.Language, _runtime.ChatSwitch(id, "webSearchEnabled"));
        if (_runtime.ShellEnabled) Setting("shellEnabled", UiText.Get("Shell"), InteractionCard.TerminalGeometry, _runtime.ChatSwitch(id, "shellEnabled"));
        bool idle = ready && _graph?.Runs.Any(run => run.IsLive) != true;
        entries.Add(new("ChatTools", UiText.Get("Tools"), BuildIcon, () => _toolPanels.ShowSessionTools(id), ready && config is not null));
        entries.Add(new("ComposerCompactMenu", UiText.Get("Context Compact"), "M8 19h3v3h2v-3h3l-4-4-4 4zM16 4h-3V1h-2v3H8l4 4 4-4zM4 9v2h16V9H4zM4 12h16v2H4z",
            async () => { if (CurrentPage(id, epoch)) await _compact.ConfigureAsync(_conversationId, _configuration); }, idle && _graph is not null && config is not null));
        entries.Add(new("ComposerAdvancedMenu", UiText.Get("Advanced"), GenerationSettingsIcon, async () => await AdvancedSettingsAsync(), idle));
        OpenMessageMenu(ToolsButton, entries, above: true);
    }

    private void ProviderModelsChanged(string? previous, string? current)
    {
        if (_windowClosed || _closingRuntime) return;
        if (previous != null && _models.Draft == previous) _models.Draft = current;
        RefreshChatModel(_graph?.Conversation.ModelId ?? _models.Draft);
    }

    private void ShowModel(string? label)
    {
        if (label != null) ModelSlot.ShowLabel(label, ReducedMotion);
        ToolsButton.IsEnabled = label != null;
    }

    private void RefreshChatModel(string? id) => _ = _models.LoadChatModelAsync(id);

    private async void ShowChatModels(object? sender, RoutedEventArgs e)
    {
        if (_models.Selecting || ConversationSwitching || ComposerLocked || _loadingConversation) return;
        var owner = _graph?.Conversation;
        var overlay = ActiveOverlay;
        long epoch = _selectionEpoch;
        if (!await _models.LoadChatModelAsync(owner?.ModelId ?? _models.Draft, menu: true) ||
            _models.Selecting || ConversationSwitching || ComposerLocked || _loadingConversation ||
            ActiveOverlay is { } active && active != overlay || _moreMenu != null) return;
        var names = _runtime.ReadModelNames();
        var entries = _models.State.Choices
            .Select((choice, index) => MaterialModelChoice.MenuItem(names, choice.Reference.Prefixed, "ChatModel" + index,
                async () => await _models.SelectChatModelAsync(epoch, owner, choice.Reference),
                selected: choice == _models.State.Selected)).ToList();
        if (entries.Count == 0) entries.Add(new("NoChatModels", UiText.Get("No models added"), "", () => { }, false));
        OpenMessageMenu(ModelButton, entries, above: true);
    }

    private async Task PickSystemPromptAsync()
    {
        string conversation = _conversationId;
        await SystemPromptSelectorAsync(_runtime.ReadConversationSystemPromptId(conversation),
            selected => _runtime.SetConversationSystemPromptAsync(conversation, selected));
        RefreshContextUsage();
    }
}
