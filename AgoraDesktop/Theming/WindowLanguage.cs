using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class WindowLanguage(
    Window host, WelcomePresentation welcome, ContextPresentation context, Action initialize,
    Func<DesktopSettingsPage?> page, Action reopen)
{
    internal void Apply()
    {
        Control Find(string name) => host.FindControl<Control>(name)!;
        var draft = host.FindControl<MaterialPlainTextField>("DraftInput")!;
        var search = host.FindControl<MaterialPlainTextField>("ConversationSearch")!;
        welcome.UpdateLanguage();
        host.FindControl<TextBlock>("DrawerTasksLabel")!.Text = Get("Tasks");
        host.FindControl<TextBlock>("DrawerNewChatLabel")!.Text = Get("New Chat");
        host.FindControl<TextBlock>("DrawerSettingsLabel")!.Text = Get("Settings");
        AutomationProperties.SetName(Find("SettingsButton"), Get("Settings"));
        AutomationProperties.SetName(Find("NewChatButton"), Get("New Chat"));
        host.FindControl<TextBlock>("SearchEmpty")!.Text = Get("No conversations");
        draft.PlaceholderText = Get("Ask Agora anything...");
        search.PlaceholderText = Get("Search");
        AutomationProperties.SetName(Find("LoopStop"), Get("Stop loop"));
        AutomationProperties.SetName(Find("DrawerToggle"), Get("Conversations"));
        AutomationProperties.SetName(Find("MoreButton"), Get("More"));
        AutomationProperties.SetName(Find("ScrollBottomButton"), Get("Scroll to bottom"));
        AutomationProperties.SetName(draft, Get("Message draft"));
        AutomationProperties.SetName(Find("ExpandComposer"), Get("Expand composer"));
        AutomationProperties.SetName(Find("AttachButton"), Get("Attach File"));
        AutomationProperties.SetName(Find("ModelButton"), Get("Select Model"));
        AutomationProperties.SetName(Find("ContextButton"), context.Usage is { } usage
            ? UiText.Detail(Get("Context"), UiText.ContextLabel(usage)) : Get("Context"));
        AutomationProperties.SetName(Find("SendButton"), Get(host.FindControl<ChatComposer>("ComposerHost")!.SendAction));
        AutomationProperties.SetName(Find("ToolsButton"), Get("Tools"));
        AutomationProperties.SetName(Find("VoiceMic"), Get("Voice input"));
        AutomationProperties.SetName(Find("CollapseComposer"), Get("Collapse composer"));
        AutomationProperties.SetName(Find("DrawerSearchToggle"), Get("Search Conversations"));
        AutomationProperties.SetName(search, Get("Search Conversations"));
        AutomationProperties.SetName(Find("ClearConversationSearch"), Get("Clear search"));
        AutomationProperties.SetName(Find("DetailHandle"), Get("Expand details"));
        AutomationProperties.SetName(Find("DetailBack"), Get("Back"));
        AutomationProperties.SetName(Find("CloseDetails"), Get("Close"));
    }

    internal void Rebuild(Vector offset)
    {
        if (page() == null) return;
        initialize();
        Apply();
        reopen();
        var current = page();
        Dispatcher.UIThread.Post(() =>
        {
            if (current == null || page() != current) return;
            current.Viewport.Offset = offset;
            current.GetVisualDescendants().OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)?.Focus();
        }, DispatcherPriority.Loaded);
    }
}
