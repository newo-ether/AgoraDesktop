using System;
using System.Reflection;

namespace AgoraDesktop;

// Desktop counterpart of Android's packageName plus packageInfo versionName/longVersionCode.
internal static class AppIdentity
{
    public const string Name = "AgoraDesktop";

    public static string VersionName { get; } = ReadVersionName();

    // Android builds derive this from the store version; the desktop keeps the same
    // major*10000 + minor*100 + build shape so the rating endpoint sees a comparable number.
    public static long VersionCode { get; } = ReadVersionCode();

    private static string ReadVersionName()
    {
        var assembly = typeof(AppIdentity).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational)) return informational.Split('+')[0];
        var version = assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{Math.Max(0, version.Major)}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
    }

    private static long ReadVersionCode()
    {
        var parts = VersionName.Split('.');
        return Segment(parts, 0) * 10000 + Segment(parts, 1) * 100 + Segment(parts, 2);
    }

    private static long Segment(string[] parts, int index) =>
        index < parts.Length && long.TryParse(parts[index], out long value) && value > 0 ? value : 0;
}
