using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void ApplyLanguage()
    {
        UpdateWelcomeLanguage();
        DrawerTasksLabel.Text = Get("Tasks");
        DrawerNewChatLabel.Text = Get("New Chat");
        DrawerSettingsLabel.Text = Get("Settings");
        AutomationProperties.SetName(SettingsButton, Get("Settings"));
        AutomationProperties.SetName(NewChatButton, Get("New Chat"));
        SearchEmpty.Text = Get("No conversations");
        DraftInput.PlaceholderText = Get("Ask Agora anything...");
        ConversationSearch.PlaceholderText = Get("Search");
        AutomationProperties.SetName(LoopStop, Get("Stop loop"));
        AutomationProperties.SetName(DrawerToggle, Get("Conversations"));
        AutomationProperties.SetName(MoreButton, Get("More"));
        AutomationProperties.SetName(ScrollBottomButton, Get("Scroll to bottom"));
        AutomationProperties.SetName(DraftInput, Get("Message draft"));
        AutomationProperties.SetName(ExpandComposer, Get("Expand composer"));
        AutomationProperties.SetName(AttachButton, Get("Attach File"));
        AutomationProperties.SetName(ModelButton, Get("Select Model"));
        AutomationProperties.SetName(ContextButton, _contextUsage == null
            ? Get("Context") : UiText.Detail(Get("Context"), UiText.ContextLabel(_contextUsage)));
        AutomationProperties.SetName(SendButton, Get(_composerState?.Send.Action ?? "Send"));
        AutomationProperties.SetName(ToolsButton, Get("Tools"));
        AutomationProperties.SetName(VoiceMic, Get("Voice input"));
        AutomationProperties.SetName(CollapseComposer, Get("Collapse composer"));
        AutomationProperties.SetName(DrawerSearchToggle, Get("Search Conversations"));
        AutomationProperties.SetName(ConversationSearch, Get("Search Conversations"));
        AutomationProperties.SetName(ClearConversationSearch, Get("Clear search"));
        AutomationProperties.SetName(DetailHandle, Get("Expand details"));
        AutomationProperties.SetName(DetailBack, Get("Back"));
        AutomationProperties.SetName(CloseDetails, Get("Close"));
    }

    private void RebuildLanguagePage(Vector offset)
    {
        if (_settingsShell == null || _closingRuntime || _windowClosed) return;
        var previousFocus = _settingsFocusReturn;
        UiText.Initialize(_runtime);
        ApplyLanguage();
        RenderConversations();
        UpdateChatTitle();
        UpdateLoopCountdown();
        RefreshChatModel(_presentedModel);
        _settingsNavigation?.Cancel();
        Shell.Children.Remove(_settingsShell);
        _settingsNavigation = null; _settingsShell = null; _settingsPage = null; _settingsDestination = "";
        OpenSection(false, "language");
        _settingsFocusReturn = previousFocus;
        var current = _settingsPage;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closingRuntime || _windowClosed || current == null || _settingsPage != current) return;
            current.Viewport.Offset = offset;
            current.GetVisualDescendants().OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)?.Focus();
        }, DispatcherPriority.Loaded);
    }
}
