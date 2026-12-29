using System;
using Agora.Storage;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class AutomationSettings(SettingToggle automation, IToolSettingsHost surface)
{
    public void Render(Page page)
    {
        if (!surface.IsCurrent(page)) return;
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Tools", Page.Switch("SettingsAutomationTools", "Access Tasks and Loops",
            "Let the model create and manage tasks or start and stop conversation loops.", RoundedIcons.Repeat,
            () => automation.Enabled, () =>
            {
                try
                {
                    if (!surface.IsCurrent(page)) return;
                    automation.Toggle();
                    surface.ToolsChanged();
                }
                catch (Exception error) { surface.Notice(error.Message); }
            })));
    }
}
