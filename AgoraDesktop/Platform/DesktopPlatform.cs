using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal interface IVoiceVision : IDisposable
{
    internal const string ShareScreenIcon = "M20 18c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2H4c-1.1 0-2 .9-2 2v10c0 1.1.89 2 2 2H1c-.55 0-1 .45-1 1s.45 1 1 1h22c.55 0 1-.45 1-1s-.45-1-1-1h-3zm-7-3.53v-2.19c-2.78 0-4.61.85-6 2.72.56-2.67 2.11-5.33 6-5.87V7l3.61 3.36c.21.2.21.53 0 .73L13 14.47z";
    event Action? Ended;
    Task StartAsync(Window owner, bool screen, CancellationToken token);
    Task<byte[]?> SnapshotAsync(CancellationToken token);
}

internal interface IPcmOutput : IDisposable
{
    Task DrainAsync(CancellationToken token) => Task.CompletedTask;
    Task WriteAsync(byte[] bytes, int count, Func<bool> playing, Func<bool> muted, CancellationToken token);
}

internal interface IDesktopNotifications
{
    void Show(string chat, string message);
    void Clear(string chat);
}

internal sealed record TrayActions(Action Restore, Action NewChat, Action Settings, Action Quit, Action<PixelPoint> ContextMenu);

// Compose native implementations once. Windows and Linux share the window, all
// navigation/state and close-to-tray semantics. No native handle escapes here.
internal abstract partial class DesktopPlatform
{
    internal static DesktopPlatform Current { get; } = Create();

    private static DesktopPlatform Create()
    {
#if !AGORA_LINUX_PACKAGE
        if (OperatingSystem.IsWindows()) return new WindowsDesktopPlatform();
#endif
#if !AGORA_WINDOWS_PACKAGE
        if (OperatingSystem.IsLinux()) return new LinuxDesktopPlatform();
#endif
        throw new PlatformNotSupportedException();
    }

    // Installers may need a separate entry point even while a chat window exists.
    internal virtual bool SessionScopedInstance => true;
    internal virtual int? RunSetup(string[] args, System.Threading.Mutex instance) => null;
    internal virtual bool AlwaysRecognizesOffline => false;
    internal abstract System.Collections.Generic.IEnumerable<string> ChineseFormulaFonts { get; }
    internal abstract string NotificationsHeading { get; }
    internal abstract ICallAudio Audio { get; }
    internal abstract HtmlBrowser CreatePreview(nint parent, string html, Avalonia.Media.Color background,
        Avalonia.Media.Color foreground, bool dark, Action failure, Action<Uri> external, HtmlImageSet? images);
    internal abstract IVoiceVision CreateVision();
    internal abstract IPcmOutput CreatePcmOutput();
    internal abstract string ResolveMediaTool(string name);

    internal abstract AppBuilder Configure(AppBuilder builder);
    internal virtual IDisposable? EnterPresentation() => null;
    internal abstract void AttachFrame(Window window);
    internal abstract void SetCaption(Window window, Color surface);
    internal abstract bool RestoreExisting();
    internal abstract IDisposable CreateTray(TrayActions actions);
    internal abstract IDesktopNotifications Notifications(Func<string, bool> inCall);
    internal virtual uint WheelLines => 3;
    internal virtual bool PrecisionPointer => false;
}
