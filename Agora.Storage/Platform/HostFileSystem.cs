namespace Agora.Storage;

// Only the host filesystem uses this comparison. Wire IDs and archive keys keep
// their portable comparison rules regardless of the machine reading them.
internal static class HostFileSystem
{
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
