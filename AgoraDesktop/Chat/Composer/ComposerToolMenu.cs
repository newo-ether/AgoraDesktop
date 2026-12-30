using Agora.Storage;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Providers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static AgoraDesktop.SettingsIcons;
using static AgoraDesktop.ThinkingControls;

namespace AgoraDesktop;

internal readonly record struct ComposerMenuState(
    string Id, long Epoch, StoredConversation? Owner, DesktopModelReference? Model,
    OpenAiChatConfiguration? Configuration, bool Blocked, bool Live, bool Closed);

internal sealed class ComposerToolMenu(
    Func<ComposerMenuState> current, SessionToolPanels panels, SessionToolCommands commands,
    ISettingsSurface surface, PageMenus menus, ManualCompaction compact,
    Func<string, DesktopModelReference?, GenerationParameterEdit> editParameters, Action refreshContext)
{
    private enum Availability { Enabled, Disabled, SwitchLocked }

    private async Task AdvancedSettingsAsync()
    {
        var page = current();
        if (page.Closed || surface.DialogOpen || page.Live) return;
        var dialog = new AdvancedSettingsDialog(surface, editParameters(page.Id, page.Model));
        await surface.ShowAsync(dialog, dialog);
        var restored = current();
        if (!restored.Closed && page.Id == restored.Id) refreshContext();
    }

    private async Task CompactAsync(string id, long epoch)
    {
        var page = current();
        if (!page.Closed && page.Id == id && page.Epoch == epoch)
            await compact.ConfigureAsync(page.Id, page.Configuration);
    }

    internal void Show(Control anchor)
    {
        var page = current();
        string id = page.Id;
        var config = page.Configuration;
        long epoch = page.Epoch;
        var entries = new List<MaterialMenuItem>();
        bool ready = !page.Blocked;
        var thinking = commands.ReadChatThinking(id);
        void Setting(string key, string label, string icon, bool value, Action? details = null,
            string? summary = null, Availability availability = Availability.Enabled, string? badge = null)
        {
            var mark = panels.SwitchControl(key, label, value, next => commands.SetChatSwitchAsync(id, key, next));
            mark.IsEnabled = availability == Availability.Enabled;
            entries.Add(new("Chat_" + key, label, icon, details ??
                (() => mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))), ready && availability != Availability.Disabled, KeepOpen: details is null, Trailing: mark,
                SupportingText: summary is null ? null : enabled => enabled ? summary : UiText.Get("Off"), Badge: badge));
        }
        // The webui and Android bottom bar always list the Thinking entry; a model without
        // thinking capability keeps a disabled row instead of hiding it.
        var controls = config?.ControlsFor(thinking) ?? new ModelControls(false, false, false, false, [], false);
        thinking = config?.DisplayThinking(thinking) ?? new DesktopThinkingOptions(Enabled: false);
        string effort = thinking.BudgetEnabled ? UiText.Format("%1$d tokens", thinking.BudgetTokens) :
            controls.Efforts.Length == 0 ? UiText.Get("On") : ThinkingOptionLabel(thinking.Effort);
        Action? panel = config is not null && (controls.Budget || controls.Efforts.Length > 0) ? () => panels.ShowThinkingPanel(id, false) : null;
        // A locked switch must not disable the separate effort/budget action.
        bool locked = !controls.CanDisable && thinking.Enabled;
        var availability = !controls.Thinking || (locked && panel is null) ? Availability.Disabled :
            locked ? Availability.SwitchLocked : Availability.Enabled;
        Setting("thinkingEnabled", UiText.Get("Thinking"), ThinkingSettingsIcon, thinking.Enabled, panel, effort, availability);
        if (config is not null)
        {
            if (config.Protocol == ProviderProtocol.Gemini)
            {
                Setting("codeExecutionEnabled", UiText.Get("Code Execution"), InteractionCard.TerminalGeometry, commands.ChatSwitch(id, "codeExecutionEnabled"), badge: "Gemini");
                Setting("googleSearchEnabled", UiText.Get("Google Search"), ProviderIcons.For("Google"), commands.ChatSwitch(id, "googleSearchEnabled"), badge: "Gemini");
            }
            if (config.SupportsDeepSeekSearch)
            {
                if (thinking.Enabled && thinking.Effort != "none")
                    Setting("openAiWebSearchEnabled", UiText.Get("DeepSeek Search"), ProviderIcons.For("DeepSeek"), commands.ChatSwitch(id, "openAiWebSearchEnabled"), badge: "DeepSeek");
                else
                    entries.Add(new("Chat_DeepSeekSearch", UiText.Get("DeepSeek Search"), ProviderIcons.For("DeepSeek"), () => { }, false,
                        Trailing: panels.SwitchControl("DeepSeekOff", UiText.Get("DeepSeek Search"), false, _ => Task.CompletedTask),
                        SupportingText: _ => UiText.Get("Enable Thinking first"), Badge: "DeepSeek"));
            }
            if (controls.ServiceTier)
                Setting("openAiServiceTierEnabled", UiText.Get("Service Tier"), ServiceTierSettingsIcon, thinking.ServiceTierEnabled,
                    () => panels.ShowThinkingPanel(id, true), ThinkingOptionLabel(thinking.ServiceTier));
            if (config.ResponsesApi)
                Setting("openAiWebSearchEnabled", UiText.Get("OpenAI Search"), ProviderIcons.For("OpenAI"), commands.ChatSwitch(id, "openAiWebSearchEnabled"), badge: "OpenAI");
        }
        if (commands.WebSearchEnabled()) Setting("webSearchEnabled", UiText.Get("Web Search"), RoundedIcons.Language, commands.ChatSwitch(id, "webSearchEnabled"));
        if (commands.ShellEnabled()) Setting("shellEnabled", UiText.Get("Shell"), InteractionCard.TerminalGeometry, commands.ChatSwitch(id, "shellEnabled"));
        bool idle = ready && !page.Live;
        entries.Add(new("ChatTools", UiText.Get("Tools"), ChatIcons.Build, () => panels.ShowSessionTools(id), ready && config is not null));
        entries.Add(new("ComposerCompactMenu", UiText.Get("Context Compact"), "M8 19h3v3h2v-3h3l-4-4-4 4zM16 4h-3V1h-2v3H8l4 4 4-4zM4 9v2h16V9H4zM4 12h16v2H4z",
            async () => await CompactAsync(id, epoch), idle && page.Owner is not null && config is not null));
        entries.Add(new("ComposerAdvancedMenu", UiText.Get("Advanced"), GenerationSettingsIcon, async () => await AdvancedSettingsAsync(), idle));
        menus.Open(anchor, entries, above: true);
    }
}
