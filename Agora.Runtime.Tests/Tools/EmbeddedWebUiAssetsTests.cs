using System.Security.Cryptography;
using System.Text;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class EmbeddedWebUiAssetsTests
{
    // Android WebUI tree 297a45d8994b40061e7e2ec93863d21d8b04d307. Keep shared capabilities in the client, including flags that
    // Desktop deliberately leaves unset. Desktop also serves its native fonts and license.
    private const string AndroidFingerprint = "33705f54d79d8cf6eb15e634f0d858ea4658dfffabe06026f0676cbd1597c378";

    [Fact]
    public void EmbeddedClientMatchesAndroid()
    {
        var assembly = typeof(WebUiService).Assembly;
        var files = assembly.GetManifestResourceNames()
            .Select(name => (Path: name.Replace('\\', '/'), Name: name))
            .Where(item => item.Path.StartsWith("WebUi/", StringComparison.Ordinal) && item.Path != "WebUi/LICENSE"
                && !item.Path.StartsWith("WebUi/Fonts/", StringComparison.Ordinal))
            .ToDictionary(item => item.Path[6..], item =>
            {
                using var stream = assembly.GetManifestResourceStream(item.Name)!;
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return Digest(item.Path, buffer.ToArray());
            }, StringComparer.Ordinal);

        // When both projects are checked out, also catch changes made on Android only.
        var root = Environment.GetEnvironmentVariable("AGORA_ANDROID_WEBUI");
        if (string.IsNullOrWhiteSpace(root))
        {
            var repo = new DirectoryInfo(AppContext.BaseDirectory);
            while (repo != null && !File.Exists(Path.Combine(repo.FullName, "AgoraDesktop.slnx"))) repo = repo.Parent;
            if (repo?.Parent is { } parent)
            {
                var sibling = Path.Combine(parent.FullName, "Agora", "app", "src", "main", "assets", "webui");
                if (Directory.Exists(sibling)) root = sibling;
            }
        }
        if (!string.IsNullOrWhiteSpace(root))
        {
            var android = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), StringComparer.Ordinal);
            Assert.Equal(android.Keys.Order(StringComparer.Ordinal), files.Keys.Order(StringComparer.Ordinal));
            foreach (var (path, file) in android)
                Assert.True(files[path].SequenceEqual(Digest(path, File.ReadAllBytes(file))), $"WebUI drift in {path}");
        }
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, digest) in files.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            fingerprint.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            fingerprint.AppendData(digest);
        }
        Assert.Equal(AndroidFingerprint, Convert.ToHexStringLower(fingerprint.GetHashAndReset()));
    }

    private static byte[] Digest(string path, byte[] bytes)
    {
        if (Path.GetExtension(path) is ".css" or ".html" or ".js" or ".mjs" or ".svg" or ".LICENSE")
            bytes = Encoding.UTF8.GetBytes(new UTF8Encoding(false, true).GetString(bytes).Replace("\r\n", "\n"));
        return SHA256.HashData(bytes);
    }
}
