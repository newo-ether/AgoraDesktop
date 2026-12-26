using System.Security.Cryptography;
using System.Text;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class EmbeddedWebUiAssetsTests
{
    // Android WebUI tree 331bc7a67002905087a1929aae646d4086ad9b81. Keep shared capabilities in the client, including flags that
    // Desktop deliberately leaves unset. Desktop also serves its native fonts and license.
    private const string AndroidFingerprint = "4c57ad11d43144d7b602f1fb659713b57d879874f604d88dd48c79612dc222a9";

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
