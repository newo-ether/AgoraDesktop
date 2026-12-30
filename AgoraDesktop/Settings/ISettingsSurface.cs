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
    Task<string?> ShowAsync(MaterialPageDialog dialog, Control? focus);
    Task<bool> ConfirmAsync(string title, string message, string action,
        Func<MaterialPageDialog, Control, Task<string?>>? present = null, string cancel = "Cancel");
    Action? ShowMenu(Control anchor, IEnumerable<MaterialMenuItem> items, Action? onClosed = null);
    void Notice(string text);
}
