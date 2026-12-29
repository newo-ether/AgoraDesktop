namespace AgoraDesktop;

internal interface IToolSettingsHost : ISettingsSurface
{
    void ShowEditor(DesktopSettingsPage page, string category, bool document = true);
    void ReturnToCategory(string category);
    void ToolsChanged();
}
