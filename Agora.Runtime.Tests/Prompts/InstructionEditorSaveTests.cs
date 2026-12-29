using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class InstructionEditorSaveTests
{
    [Fact]
    public void DeleteRequiresTheBodyDescriptionAndRevisionShownWhenConfirming()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        store.Create("target", "body", "one");
        var before = store.ReadFile("target");
        store.Save(before, before with { Description = "two" });
        Assert.Throws<InvalidOperationException>(() => store.Delete(before, store.ModifiedTicks("target")));
        var current = store.ReadFile("target");
        Assert.Equal("two", current.Description);
        var time = store.ModifiedTicks("target");
        Assert.Throws<InvalidOperationException>(() => store.Delete(current, time - 1));
        store.Delete("target");
        store.Create("target", "replacement", "two");
        Assert.Throws<InvalidOperationException>(() => store.Delete(current, store.ModifiedTicks("target")));
        Assert.Equal("replacement", store.Read("target"));
        store.Create("other", "keep", "");
        store.Delete(store.ReadFile("target"), store.ModifiedTicks("target"));
        Assert.Equal("other.md", Assert.Single(store.List()).Name);
    }

    [Fact]
    public void FrozenDraftSavesBodyDescriptionAndRenameAndRejectsStaleEditor()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        store.Create("original", "before", "description");
        var expected = new StoredInstructionFile("original.md", "before", "description");
        var desired = new StoredInstructionFile("renamed", "after", "updated");
        store.Save(expected, desired);
        Assert.Equal("after", store.Read("renamed"));
        Assert.Equal(new SavedInstructionFile("renamed.md", "updated"), Assert.Single(store.List()));
        var stale = new StoredInstructionFile("renamed.md", "after", "updated");
        store.Edit("renamed", "patch", oldString: "after", newString: "concurrent");
        Assert.Throws<InvalidOperationException>(() => store.Save(stale, desired with { Content = "lost update" }));
        Assert.Equal("concurrent", store.Read("renamed"));
        Assert.Equal("updated", Assert.Single(store.List()).Description);
    }

    [Fact]
    public void DuplicateRenameAndUnsafeNamePreserveAllExistingContentAndMetadata()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        store.Create("one", "one", "desc1"); store.Create("two", "two", "desc2");
        var before = store.Capture();
        var expected = before.Single(item => item.Name == "one.md");
        Assert.Throws<IOException>(() => store.Save(expected, new("two", "must not replace", "wrong")));
        Assert.Throws<ArgumentException>(() => store.Save(expected, new("../escape", "must not write")));
        Assert.Equal(before, store.Capture());
    }

    [Fact]
    public void MetadataPublicationFailureRollsBackEditedBody()
    {
        string root = DesktopRuntimeTests.Paths().Root;
        var store = new InstructionFileStore(root, "meta.json");
        store.Create("one", "keep");
        var expected = new StoredInstructionFile("one.md", "keep");
        string metadata = Path.Combine(root, "meta.json");
        File.Delete(metadata); Directory.CreateDirectory(metadata);
        Assert.Throws(OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException), () => store.Save(expected, new("renamed", "must roll back", "changed")));
        Assert.Equal("keep", store.Read("one"));
        Assert.False(File.Exists(Path.Combine(root, "renamed.md")));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
    }
}
