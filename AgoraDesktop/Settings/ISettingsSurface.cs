using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace AgoraDesktop;

// Pages can present modal feedback without gaining access to the conversation,
// the runtime or the window's settings navigation state.
internal interface ISettingsSurface
{
    bool IsCurrent(DesktopSettingsPage page);
    SettingsWrites Writes { get; }
    bool ReducedMotion { get; }
    bool Closing { get; }
    bool DialogOpen { get; }
    bool MenuOpen { get; }
    double ClientHeight { get; }
    Task<string?> ShowAsync(WebPageDialog dialog, Control? focus);
    Task<bool> ConfirmAsync(string title, string message, string action,
        Func<WebPageDialog, Control, Task<string?>>? present = null, string cancel = "Cancel");
    Action? ShowMenu(Control anchor, IEnumerable<WebMenuItem> items, Action? onClosed = null);
    void Notice(string text);
}
