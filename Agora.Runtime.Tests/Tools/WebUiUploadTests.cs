using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebUiUploadTests
{
    private sealed class SlowUpload() : MemoryStream("staged"u8.ToArray())
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task RetiredUploadCannotWriteIntoReopenedDraftWithIdenticalOwnerAndEpoch()
    {
        var token = TestContext.Current.CancellationToken;
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        const string owner = "web-fixture-draft";
        long epoch = runtime.Store.CaptureDraftEpoch(owner);
        var first = new BrowserDraftTarget(1, owner, epoch, null);
        using var stream = new SlowUpload();
        var upload = runtime.UploadWebUiAsync(first, "first.txt", stream, true, token);
        try
        {
            await stream.Started.Task.WaitAsync(token);
            first.Retire();
            runtime.TryWriteComposerText(owner, "next draft", epoch);
        }
        finally { stream.Release.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => upload);
        var next = runtime.ReadComposerDraft(owner);
        Assert.Equal("next draft", next.Text);
        Assert.Empty(next.Attachments);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(paths.Root, "media", "drafts")));

        var second = new BrowserDraftTarget(2, owner, epoch, null);
        using var valid = new MemoryStream("allowed"u8.ToArray());
        var id = await runtime.UploadWebUiAsync(second, "next.txt", valid, true, token);
        Assert.Equal(id, Assert.Single(runtime.ReadComposerDraft(owner).Attachments).Id);
    }

    [Fact]
    public async Task CancelledBodyReleasesStagingButCancellationAfterAppendKeepsTheSource()
    {
        var token = TestContext.Current.CancellationToken;
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        const string owner = "web-cancel-draft";
        var target = new BrowserDraftTarget(1, owner, runtime.Store.CaptureDraftEpoch(owner), null);
        using var slow = new SlowUpload();
        using var before = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = runtime.UploadWebUiAsync(target, "interrupted.txt", slow, true, before.Token);
        await slow.Started.Task.WaitAsync(token);
        before.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(runtime.ReadComposerDraft(owner).Attachments);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(paths.Root, "media", "drafts")));

        using var after = CancellationTokenSource.CreateLinkedTokenSource(token);
        void CancelAfterCommit(string id)
        {
            if (id != owner) return;
            after.Cancel();
            target.Retire();
        }
        runtime.ComposerDraftChanged += CancelAfterCommit;
        string accepted;
        using var valid = new MemoryStream("accepted"u8.ToArray());
        try { accepted = await runtime.UploadWebUiAsync(target, "accepted.txt", valid, true, after.Token); }
        finally { runtime.ComposerDraftChanged -= CancelAfterCommit; }
        Assert.True(after.IsCancellationRequested);
        var saved = Assert.Single(runtime.ReadComposerDraft(owner).Attachments);
        Assert.Equal(accepted, saved.Id);
        Assert.Equal("accepted", await File.ReadAllTextAsync(saved.StagedPath, token));
    }

    [Fact]
    public async Task TwoConnectionsSharingOneDraftCannotBothAppendTheLastAllowedAttachment()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        const string owner = "web-shared-draft";
        long epoch = store.CaptureDraftEpoch(owner);
        var token = TestContext.Current.CancellationToken;
        static DraftAttachment Item(int id) => new($"item{id}", "test.txt", "file", null, "ready", Type: "file");
        store.UpdateComposerDraft(owner, draft => draft with
        {
            Attachments = Enumerable.Range(0, BrowserDraftTarget.MaxAttachments - 1).Select(Item).ToArray()
        });
        bool Append(int index)
        {
            try { return new BrowserDraftTarget(index, owner, epoch, null).TryAppend(store, Item(index), null, token); }
            catch (InvalidDataException) { return false; }
        }
        var outcomes = await Task.WhenAll(Task.Run(() => Append(101), token), Task.Run(() => Append(102), token));
        Assert.Single(outcomes, accepted => accepted);
        Assert.Equal(BrowserDraftTarget.MaxAttachments, store.ReadComposerDraft(owner).Attachments.Count);
    }
}
