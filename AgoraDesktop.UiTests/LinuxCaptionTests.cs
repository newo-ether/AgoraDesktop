using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class LinuxCaptionTests
{
    internal static async Task RunAsync()
    {
        Check(LinuxWindowControls.SupportsGtk("XID", "x11", null, null) &&
            !LinuxWindowControls.SupportsGtk("HWND", "x11", null, null) &&
            !LinuxWindowControls.SupportsGtk("wl_surface", null, null, null) &&
            !LinuxWindowControls.SupportsGtk("XID", " wayland ", null, null) &&
            !LinuxWindowControls.SupportsGtk("XID", "Wayland", null, null) &&
            !LinuxWindowControls.SupportsGtk("XID", null, "wayland-0", null) &&
            !LinuxWindowControls.SupportsGtk("XID", "x11", null, "4"),
            "Only X11 can embed the GTK caption helper, including when XWayland advertises XID");
        var owner = new Window { Content = new Border(), Width = 480, Height = 300 };
        owner.Resources["Surface"] = Brushes.White;
        owner.Resources["OnSurface"] = Brushes.Black;
        var frame = ClientWindowFrame.Attach(owner);
        bool closed = false;
        owner.Closed += (_, _) => closed = true;
        try
        {
            LinuxWindowControls.TryAttach(owner, frame);
            owner.Show();
            await Task.Delay(160);
            var native = frame.GetVisualDescendants().OfType<LinuxWindowControls>().SingleOrDefault();
            if (!LinuxWindowControls.SupportsGtk(owner.TryGetPlatformHandle()?.HandleDescriptor,
                    Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
                    Environment.GetEnvironmentVariable("WAYLAND_SOCKET")))
                Check(native == null, "A non-X11 session never mounts a caption child");
            if (native?.IsVisible == true)
            {
                Check(native.Bounds.Width == 131 && native.Bounds.Height == 32,
                    "The GTK child occupies 131 by 32 logical pixels on X11");
                return;
            }
            Check(frame.SystemControls.Bounds is { Width: 138, Height: 32 } &&
                new[] { frame.Minimize, frame.Maximize, frame.Close }.All(b => b.IsEffectivelyVisible &&
                    b.Bounds is { Width: 46, Height: 32 } && !string.IsNullOrEmpty(AutomationProperties.GetName(b))),
                "Managed caption exposes three named controls without a native overlay");
            owner.CanMinimize = owner.CanMaximize = false;
            Check(!frame.Minimize.IsEffectivelyVisible && !frame.Maximize.IsEffectivelyVisible &&
                frame.Close.IsEffectivelyVisible, "Managed controls follow window restrictions");
            owner.CanMinimize = owner.CanMaximize = true;
            Check(frame.Minimize.IsEffectivelyVisible && frame.Maximize.IsEffectivelyVisible,
                "Managed controls can be restored without attaching a native overlay");
            frame.Close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(closed, "Managed close button still closes its window");
        }
        finally { if (!closed) owner.Close(); }
    }
}
