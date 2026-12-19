using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

// Android util/CrashReporter.install: installed before Avalonia starts so startup crashes are
// captured too. The report stays on disk until the next launch offers to send it.
internal static class CrashReports
{
    private static DesktopCrashReporter? installed;

    public static void Install()
    {
        if (installed is not null) return;
        installed = new DesktopCrashReporter(DesktopDataPaths.ForCurrentUser().Root);
        installed.Install(new DesktopCrashInfo(AppIdentity.Name, AppIdentity.VersionName, AppIdentity.VersionCode));
    }

    public static void Note(string message) => installed?.Note(message);
}
