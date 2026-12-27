using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed partial class WindowsDesktopPlatform : DesktopPlatform
{
    internal override System.Collections.Generic.IEnumerable<string> ChineseFormulaFonts
    {
        get
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (string.IsNullOrEmpty(folder)) yield break;
            foreach (string name in new[] { "Deng.ttf", "simhei.ttf", "NotoSansSC-VF.ttf" })
                yield return System.IO.Path.Combine(folder, name);
        }
    }
    internal override string NotificationsHeading => "Windows notifications";
    internal override ICallAudio Audio { get; } = new WindowsCallAudio();
    internal override HtmlBrowser CreatePreview(nint parent, string html, Avalonia.Media.Color background,
        Avalonia.Media.Color foreground, bool dark, Action failure, Action<Uri> external, HtmlImageSet? images) =>
        new WindowsHtmlBrowser(parent, html, background, foreground, dark, failure, external, images);
    internal override IVoiceVision CreateVision() => new WindowsVoiceVision();
    internal override IPcmOutput CreatePcmOutput() => new WindowsPcmOutput();
    internal override string ResolveMediaTool(string name)
    {
        var exe = name + ".exe";
        foreach (string item in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            var folder = item.Trim('"');
            if (!System.IO.Path.IsPathFullyQualified(folder)) continue;
            var file = System.IO.Path.Combine(folder, exe);
            if (System.IO.File.Exists(file)) return file;
        }
        throw new System.IO.FileNotFoundException($"Install {exe} and add it to PATH.", exe);
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static Win32PlatformOptions PresentationOptions()
    {
        const int remoteSession = 0x1000;
        // RDP can stall the DWM-synchronized path for ~250 ms per frame.
        // Keep native composition and monitor-driven refresh on the local desktop.
        return GetSystemMetrics(remoteSession) != 0
            ? new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] }
            : new Win32PlatformOptions();
    }

    private const uint GetWheelScrollLines = 0x0068;
    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint action, uint param, out uint lines, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct InputSource { public uint DeviceType, Origin; }
    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out InputSource source);

    internal override bool PrecisionPointer => OperatingSystem.IsWindowsVersionAtLeast(6, 2) &&
        GetCurrentInputMessageSource(out var source) && source.DeviceType == 8;
    internal override uint WheelLines => SystemParametersInfoW(GetWheelScrollLines, 0, out uint count, 0) ? count : 3u;

    internal override AppBuilder Configure(AppBuilder builder) => builder.With(PresentationOptions());
    internal override IDisposable? EnterPresentation() => timeBeginPeriod(1) == 0 ? new TimerPeriod() : null;
    private sealed class TimerPeriod : IDisposable { public void Dispose() => timeEndPeriod(1); }

    internal override void AttachFrame(Window window) => WindowsFrame.Attach(window);
    internal override void SetCaption(Window window, Color surface) => WindowsFrame.ApplyCaption(window, surface);
    internal override bool RestoreExisting() => TrayIconHost.TryRestoreExisting();
    internal override IDisposable CreateTray(TrayActions actions)
    {
        var icon = new TrayIconHost();
        icon.LeftButton += actions.Restore;
        icon.RightButton += actions.ContextMenu;
        return icon;
    }

    internal override IDesktopNotifications Notifications(Func<string, bool> inCall) => new WindowsNotifications(inCall);
}
