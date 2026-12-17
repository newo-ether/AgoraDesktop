using System;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderAutomationSettings()
    {
        if (_settingsPage is not { } page || _settingsDestination != "automation") return;
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Tools", Page.Switch("SettingsAutomationTools", "Access Tasks and Loops",
            "Let the model create and manage tasks or start and stop conversation loops.", RoundedIcons.Repeat,
            () => _runtime.AutomationToolsEnabled, () =>
            {
                try
                {
                    bool next = !_runtime.AutomationToolsEnabled;
                    _runtime.Settings.Update(root => root["automationToolsEnabled"] = next);
                    RefreshContextUsage();
                }
                catch (Exception error) { Notice(error.Message); }
            })));
    }
}
