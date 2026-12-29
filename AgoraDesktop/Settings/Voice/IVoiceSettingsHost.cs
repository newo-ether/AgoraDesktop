using System;

namespace AgoraDesktop;

internal interface IVoiceSettingsHost : ISettingsSurface
{
    DesktopSettingsPage VoiceSection(string key, string title, Action back);
    void VoiceOverview();
    void VoiceChanged();
}
