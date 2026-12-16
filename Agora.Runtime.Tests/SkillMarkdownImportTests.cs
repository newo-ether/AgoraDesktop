using System.Text;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SkillMarkdownImportTests
{
    [Fact]
    public async Task StrictUtf8BomAndSizeBoundaryImportWithoutDescriptionOrSourceMutation()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        byte[] bytes = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("# Skill\nUse carefully.")];
        using var input = new MemoryStream(bytes);
        await store.CreateFromMarkdownAsync("sample.MD", input, TestContext.Current.CancellationToken);
        Assert.Equal(new("sample.md", "# Skill\nUse carefully."), store.ReadFile("sample"));
        Assert.True(input.CanRead);
        using var boundary = new MemoryStream(Enumerable.Repeat((byte)'a', 1_048_576).ToArray());
        await store.CreateFromMarkdownAsync("boundary.md", boundary, TestContext.Current.CancellationToken);
        Assert.Equal(1_048_576, store.Read("boundary").Length);
    }

    [Fact]
    public async Task InvalidAndOversizeAndCancelledImportsNeverPublishPartialFiles()
    {
        string root = DesktopRuntimeTests.Paths().Root;
        var store = new InstructionFileStore(root, "meta.json");
        using var invalid = new MemoryStream([0xc3, 0x28]);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => store.CreateFromMarkdownAsync("invalid.md", invalid, TestContext.Current.CancellationToken));
        using var oversized = new MemoryStream(new byte[1_048_577]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CreateFromMarkdownAsync("oversized.md", oversized, TestContext.Current.CancellationToken));
        using var nonMarkdown = new MemoryStream([1]);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateFromMarkdownAsync("wrong.txt", nonMarkdown, TestContext.Current.CancellationToken));
        using var unsafeName = new MemoryStream([1]);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateFromMarkdownAsync("../escape.md", unsafeName, TestContext.Current.CancellationToken));
        using var cancelled = new MemoryStream([1]);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CreateFromMarkdownAsync("cancelled.md", cancelled, cancellation.Token));
        Assert.Empty(store.List());
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task DuplicateImportKeepsExistingBodyAndDescription()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        store.Create("same", "existing", "keep description");
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("replacement"));
        await Assert.ThrowsAsync<IOException>(() => store.CreateFromMarkdownAsync("same.md", input, TestContext.Current.CancellationToken));
        Assert.Equal(new("same.md", "existing", "keep description"), store.ReadFile("same"));
    }
}
