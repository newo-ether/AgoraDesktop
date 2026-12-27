using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed partial class LinuxDesktopPlatform : DesktopPlatform
{
    // GIO, terminals and the desktop launcher can each create a different POSIX session.
    // They share one user's database, tray and installer.
    internal override bool SessionScopedInstance => false;
    internal override int? RunSetup(string[] args, System.Threading.Mutex instance) =>
        LinuxSetup.Run(args, instance);
    internal override bool AlwaysRecognizesOffline => true;
    internal override System.Collections.Generic.IEnumerable<string> ChineseFormulaFonts =>
    [
        "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/noto/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/google-noto-cjk/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/google-noto-sans-cjk-fonts/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/google-noto-sans-cjk-vf-fonts/NotoSansCJK-VF.ttc",
        "/usr/share/fonts/opentype/noto/NotoSansCJKsc-Regular.otf"
    ];
    internal override string NotificationsHeading => "Desktop notifications";
    internal override ICallAudio Audio { get; } = new LinuxCallAudio();
    internal override HtmlBrowser CreatePreview(nint parent, string html, Avalonia.Media.Color background,
        Avalonia.Media.Color foreground, bool dark, Action failure, Action<Uri> external, HtmlImageSet? images) =>
        new LinuxHtmlBrowser(parent, html, background, foreground, dark, failure, external, images);
    internal override IVoiceVision CreateVision() => new LinuxVoiceVision();
    internal override IPcmOutput CreatePcmOutput() => new LinuxPcmOutput();
    internal override string ResolveMediaTool(string name)
    {
        foreach (string folder in new[] { "/usr/bin", "/usr/local/bin" })
        {
            var file = System.IO.Path.Combine(folder, name);
            if (System.IO.File.Exists(file)) return file;
        }
        throw new System.IO.FileNotFoundException("Install ffmpeg.", name);
    }

    internal override AppBuilder Configure(AppBuilder builder) => builder;
    internal override void AttachFrame(Window window)
    {
        var frame = ClientWindowFrame.Attach(window);
        LinuxWindowControls.TryAttach(window, frame);
    }
    internal override void SetCaption(Window window, Color surface) { } // Bound to the shared palette.

    internal override bool RestoreExisting() => LinuxTrayIconHost.TryRestore();
    internal override IDisposable CreateTray(TrayActions actions) =>
        new LinuxTrayIconHost(actions.Restore, actions.NewChat, actions.Settings, actions.Quit);
    internal override IDesktopNotifications Notifications(Func<string, bool> inCall) => new LinuxNotifications(inCall);
}
