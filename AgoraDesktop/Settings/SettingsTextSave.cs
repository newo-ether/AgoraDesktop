using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// A single mounted field or group owns its debounce. Capture the text on
// input so neither late text events nor control recycling can replace it.
internal sealed class SettingsTextSave
{
    private readonly ISettingsSurface surface;
    private readonly DesktopSettingsPage page;
    private readonly Control owner;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Action? pending;

    public SettingsTextSave(ISettingsSurface surface, DesktopSettingsPage page, Control owner)
    {
        this.surface = surface;
        this.page = page;
        this.owner = owner;
        timer.Tick += (_, _) => Flush();
        owner.DetachedFromVisualTree += (_, _) => Flush();
    }

    public void Schedule(Action save)
    {
        if (!owner.IsAttachedToVisualTree() || !surface.IsCurrent(page)) return;
        timer.Stop();
        if (pending == null) surface.Writes.Track(this);
        pending = save;
        timer.Start();
    }

    public void Flush()
    {
        if (pending is not { } save) return;
        timer.Stop();
        surface.Writes.Untrack(this);
        pending = null;
        try { save(); }
        catch (Exception error) { surface.Writes.ReportEditFailure(error, surface); }
    }
}
