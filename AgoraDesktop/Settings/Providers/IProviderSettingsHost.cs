namespace AgoraDesktop;

internal interface IProviderSettingsHost : ISettingsSurface
{
    void ShowProviderPage(DesktopSettingsPage page, bool editing, bool restoreFocus = false);
    void ReturnToProviders();
    void ModelsChanged(string? previous = null, string? current = null);
}
