using Agora.Execution;
using Agora.Storage;
using Microsoft.AspNetCore.Http;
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
        var uploads = new BrowserAttachments(runtime.Store, runtime.Imports, runtime.Paths.Root);
        var upload = uploads.UploadAsync(first, "first.txt", stream, true, "first", token);
        try
        {
            await stream.Started.Task.WaitAsync(token);
            first.Retire();
            runtime.TryWriteComposerText(owner, "next draft", epoch, token: token);
        }
        finally { stream.Release.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => upload);
        var next = runtime.ReadComposerDraft(owner);
        Assert.Equal("next draft", next.Text);
        Assert.Empty(next.Attachments);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(paths.Root, "media", "drafts")));

        var second = new BrowserDraftTarget(2, owner, epoch, null);
        using var valid = new MemoryStream("allowed"u8.ToArray());
        var id = await uploads.UploadAsync(second, "next.txt", valid, true, "next", token);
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
        var uploads = new BrowserAttachments(runtime.Store, runtime.Imports, runtime.Paths.Root);
        var pending = uploads.UploadAsync(target, "interrupted.txt", slow, true, "first", before.Token);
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
        try { accepted = await uploads.UploadAsync(target, "accepted.txt", valid, true, "next", after.Token); }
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

    private static DefaultHttpContext Request(WebBrowserSession client, Stream stream, int number, long sequence = 1)
    {
        var context = new DefaultHttpContext();
        var request = context.Request;
        request.Path = "/api/attachments/" + client.Id;
        request.Method = "POST";
        request.QueryString = new($"?name=fixture.txt&type=file&seq={sequence}&uploadId={number}");
        request.ContentType = "application/octet-stream";
        request.Body = stream;
        return context;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowBodyAndWaitingUploadReleaseOnSameDraftReopenOrDisconnect(bool end)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new WebUiSearchTests.Socket();
        var client = new WebBrowserSession(runtime, socket, "upload-cancel");
        var serving = client.ServeAsync(token);
        socket.Send(new { type = "open", seq = 1 });
        await socket.Until("context", token);
        using var slow = new SlowUpload();
        using var fast = new MemoryStream("next"u8.ToArray());
        var first = Request(client, slow, 1);
        var second = Request(client, fast, 2);
        var pending = client.AttachmentAsync(first, token);
        await slow.Started.Task.WaitAsync(token);
        var waiting = client.AttachmentAsync(second, token);
        try
        {
            if (end) socket.End();
            else
            {
                socket.Send(new { type = "open", seq = 2 });
                await socket.Until("opened", token);
            }
            await Task.WhenAll(pending, waiting).WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.Equal(409, first.Response.StatusCode);
            Assert.Equal(409, second.Response.StatusCode);
            Assert.Equal(0, fast.Position);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(runtime.Paths.Root, "media", "drafts")));
            if (!end)
            {
                var fresh = Request(client, fast, 3, 2);
                await client.AttachmentAsync(fresh, token);
                Assert.Equal(204, fresh.Response.StatusCode);
            }
        }
        finally
        {
            slow.Release.TrySetResult();
            socket.End();
            await Task.WhenAll(pending, waiting, serving).WaitAsync(token);
        }
    }

    [Fact]
    public async Task RemoteCloseDropsUnadmittedBufferedCommandsAndKeepsCommittedDraft()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new WebUiSearchTests.Socket();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.Sending = (frame, ct) => frame.GetProperty("type").GetString() == "composer" &&
            frame.GetProperty("text").GetString() == "saved" ? release.Task.WaitAsync(ct) : Task.CompletedTask;
        var serving = new WebBrowserSession(runtime, socket, "backpressure").ServeAsync(token);
        socket.Send(new { type = "open", seq = 1 });
        await socket.Until("context", token);
        socket.Send(new { type = "draft", seq = 1, revision = 1, text = "saved" });
        await socket.Until("composer", token);
        try
        {
            socket.Send(new { type = "draft", seq = 1, revision = 2, text = "behind blocked write" });
            socket.End();
            await socket.Closed.Task.WaitAsync(token);
            await serving.WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        finally { release.TrySetResult(); await serving.WaitAsync(token); }
        using var next = new WebUiSearchTests.Socket();
        var reconnect = new WebBrowserSession(runtime, next, "backpressure").ServeAsync(token);
        try
        {
            next.Send(new { type = "open", seq = 1 });
            Assert.Equal("saved", (await next.Until("composer", token)).GetProperty("text").GetString());
        }
        finally { next.End(); await reconnect.WaitAsync(token); }
    }

    [Fact]
    public async Task RemoveRequiresTheDisplayedAttachmentEvenWhenItsIdWasReused()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new WebUiSearchTests.Socket();
        var client = new WebBrowserSession(runtime, socket, "same-id");
        var serving = client.ServeAsync(token);
        string? owner = null;
        runtime.ComposerDraftChanged += id => owner = id;
        try
        {
            socket.Send(new { type = "open", seq = 1 });
            await socket.Until("context", token);
            socket.Send(new { type = "draft", seq = 1, revision = 1, text = "retain" });
            await socket.Until("composer", token);
            Assert.NotNull(owner);
            var first = new DraftAttachment("reused", "a.txt", "a.txt", "a.txt", "ready", Type: "file");
            runtime.Store.UpdateComposerDraft(owner, draft => draft with { Attachments = [first] });
            socket.Send(new { type = "open", seq = 2 });
            await socket.Until("context", token);
            var replacement = first with { FileName = "b.txt", StagedPath = "b.txt", Path = "b.txt" };
            runtime.Store.UpdateComposerDraft(owner, draft => draft with { Attachments = [replacement] });
            socket.Send(new { type = "attachment_remove", seq = 2, actionId = 1, attachmentId = "reused" });
            await socket.Until("context", token);
            Assert.Equal("b.txt", Assert.Single(runtime.ReadComposerDraft(owner).Attachments).FileName);
            socket.Send(new { type = "attachment_remove", seq = 2, actionId = 2, attachmentId = "reused" });
            await socket.Until("context", token);
            Assert.Empty(runtime.ReadComposerDraft(owner).Attachments);
        }
        finally { socket.End(); await serving.WaitAsync(token); }
    }

    [Fact]
    public async Task DuplicateUploadIdRetainsOnlyOneSourceAndOneBrowserAlias()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var socket = new WebUiSearchTests.Socket();
        var client = new WebBrowserSession(runtime, socket, "retry");
        var serving = client.ServeAsync(token);
        try
        {
            socket.Send(new { type = "open", seq = 1 });
            await socket.Until("context", token);
            using var first = new MemoryStream("first"u8.ToArray());
            using var retry = new MemoryStream("duplicate"u8.ToArray());
            var original = Request(client, first, 12);
            var duplicate = Request(client, retry, 12);
            await client.AttachmentAsync(original, token);
            await client.AttachmentAsync(duplicate, token);
            Assert.Equal(204, original.Response.StatusCode);
            Assert.Equal(409, duplicate.Response.StatusCode);
            Assert.Equal(0, retry.Position);
            var frame = await socket.Until("composer", token);
            var item = Assert.Single(frame.GetProperty("attachments").EnumerateArray());
            Assert.Equal($"web-{client.Id}-12", item.GetProperty("id").GetString());
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(runtime.Paths.Root, "media", "drafts")));
        }
        finally { socket.End(); await serving.WaitAsync(token); }
    }

    [Fact]
    public async Task RetiredDraftCannotAppendWhenItsTransactionWasWaitingOnAnotherWriter()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        const string owner = "web-writer";
        var target = new BrowserDraftTarget(1, owner, store.CaptureDraftEpoch(owner), null);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Run(() => store.UpdateComposerDraft(owner, draft =>
        {
            entered.Set();
            release.Wait(token);
            return draft with { Text = "prior" };
        }), token);
        entered.Wait(token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = Task.Run(() =>
        {
            started.TrySetResult();
            return target.TryAppend(store, new("old", "a.txt", "a.txt", "a.txt", "ready", Type: "file"), null, token);
        }, token);
        try
        {
            await started.Task.WaitAsync(token);
            await Task.Run(target.Retire, token).WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        finally { release.Set(); await writer; }
        Assert.False(await upload);
        Assert.Empty(store.ReadComposerDraft(owner).Attachments);
        Assert.Equal("prior", store.ReadComposerDraft(owner).Text);
    }
}
