namespace AgoraDesktop;

internal interface IPromptSettingsHost : ISettingsSurface
{
    void ShowPromptEditor(DesktopSettingsPage page);
    void ReturnToPrompts();
    void InstructionsChanged();
}
