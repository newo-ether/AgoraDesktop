using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

internal sealed class BlockSettingsWrite : IDisposable
{
    private readonly string file;
    private readonly FileStream? held;
    private readonly UnixFileMode saved;
    public BlockSettingsWrite(string file)
    {
        this.file = file;
        if (OperatingSystem.IsWindows()) held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        else
        {
            saved = File.GetUnixFileMode(file);
            File.SetUnixFileMode(file, saved & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) held?.Dispose();
        else File.SetUnixFileMode(file, saved);
    }
}

public sealed class SettingsPublicationTests
{
    [Fact]
    public void SameLengthUpdatesNeverReturnAnEarlierPublishedSnapshot()
    {
        var paths = DesktopRuntimeTests.Paths();
        var settings = new DesktopSettingsStore(paths);
        settings.Update(s => s["name"] = "first");
        Assert.Equal("first", settings.Read().Element.GetProperty("name").GetString());
        var stamp = File.GetLastWriteTimeUtc(paths.Settings);
        settings.Update(s => s["name"] = "later");
        File.SetLastWriteTimeUtc(paths.Settings, stamp);
        Assert.Equal("later", settings.Read().Element.GetProperty("name").GetString());
    }
}
