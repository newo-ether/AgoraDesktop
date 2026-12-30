using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationCleanupTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<StoredConversation> Import(DesktopRuntime runtime)
    {
        var paths = runtime.Paths;
        var source = Path.Combine(paths.Root, "history.json");
        await File.WriteAllTextAsync(source, """
            [{"uuid":"c","name":"Sample","chat_messages":[{"uuid":"u","sender":"human","text":"Hello"},
              {"uuid":"a","sender":"assistant","text":"Answer"}]}]
            """, Token);
        using var prepared = await ExternalHistory.PrepareAsync(source, true, Path.Combine(paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);
        return Assert.Single(runtime.Store.ReadConversations());
    }

    private static void AddChat(DesktopRuntime runtime, string id, string? parent = null)
    {
        using var db = SqliteStorageSchemaTests.Open(runtime.Paths.Database);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO conversations VALUES($id, 'test', NULL, 1, 1, 0, $payload)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$payload", parent == null ? "{}" :
            JsonSerializer.Serialize(new { origin = "subagent", parentConversationId = parent }));
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    [Fact]
    public async Task ReimportCannotRecoverDesktopChildOrBrowserDraftAndLateWritesAreRejected()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        AddChat(runtime, "child", chat.Id);
        string prefix = "web-" + new string('A', 64) + "-";
        string[] keep = ["new-chat", prefix + "draft", prefix + "other-" + chat.Id, "web-invalid-" + chat.Id];
        string[] removed = [chat.Id, prefix + chat.Id, "child", prefix + "child"];
        foreach (var owner in keep.Concat(removed)) runtime.WriteComposerText(owner, "draft");
        var epochs = removed.ToDictionary(owner => owner, runtime.Store.CaptureDraftEpoch);
        long pending = runtime.Store.CaptureDraftEpoch(prefix.Replace('A', 'B') + chat.Id);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Empty(runtime.Store.ReadConversations());
        Assert.Equal(chat.Id, (await Import(runtime)).Id);
        foreach (var owner in keep) Assert.Equal("draft", runtime.ReadComposerDraft(owner).Text);
        foreach (var owner in removed)
        {
            Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(owner));
            Assert.Null(runtime.TryWriteComposerText(owner, "late", epochs[owner], token: TestContext.Current.CancellationToken));
        }
        Assert.Null(runtime.TryWriteComposerText(prefix.Replace('A', 'B') + chat.Id, "late", pending, token: TestContext.Current.CancellationToken));
        Assert.NotNull(runtime.TryWriteComposerText(chat.Id, "fresh", runtime.Store.CaptureDraftEpoch(chat.Id), token: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FinalRootBranchDeletionUsesConversationCleanup()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        var graph = runtime.Store.ReadSnapshot(chat.Id)!;
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "draft.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        runtime.Store.UpdateComposerDraft(chat.Id, draft => draft with
        {
            Attachments = [new("file", "draft.png", path, path, "ready")]
        });
        var root = Assert.Single(graph.Messages, message => message.ParentId == null);
        Assert.True(runtime.Store.DeleteMessageBranch(chat.Id, root, graph.MessageSelections, chat.LastUpdated + 1));
        Assert.Null(runtime.Store.ReadSnapshot(chat.Id));
        Assert.False(File.Exists(path));
        Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(chat.Id));
    }

    [Fact]
    public async Task DeletesOnlyMediaWithNoRemainingReferenceAndMaintainsAggregateCounts()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        var folder = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName;
        string Create(string name, int bytes)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllBytes(file, new byte[bytes]);
            return file;
        }
        string image = Create("image.png", 45), tool = Create("tool.png", 32), video = Create("video.mp4", 99);
        string unused = Create("unowned.png", 11), external = Create(Path.Combine("..", "outside.png"), 8);
        string shared = Create("shared.png", 24), queued = Create("queued.png", 42), draft = Create("draft.png", 60);
        AddChat(runtime, "other");
        runtime.Store.UpdateComposerDraft("other", value => value with
        {
            Attachments = [new("shared", "draft.png", draft, shared, "ready")]
        });
        runtime.Store.SetQueuedMedia("other", [new JsonObjectPayload(JsonSerializer.Serialize(new { images = new[] { queued } }))]);
        using (var db = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE messages SET payload=$payload";
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new
            {
                text = unused, uri = unused, localPath = unused, thoughts = "abc", images = new[] { image, shared, draft, queued, external, image },
                segments = new[] { new { type = "tool", toolImages = new[] { new { path = tool } } } },
                attachmentMeta = JsonSerializer.Serialize(new { items = new[] { new { originalUri = video } } })
            }));
            Assert.Equal(2, cmd.ExecuteNonQuery());
        }
        var rows = runtime.Store.ReadFootprints(out long total, Token);
        Assert.Equal(302, Assert.Single(rows, row => row.Chat.Id == chat.Id).Attachments);
        Assert.Equal(313, total);
        using var presentation = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        var report = presentation.ReadFootprints(out long scanned, Token);
        Assert.Equal(total, scanned);
        Assert.Equal(rows.Select(row => (row.Chat.Id, row.Messages, row.Bytes)),
            report.Select(row => (row.Chat.Id, row.Messages, row.Bytes)));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => runtime.Store.ReadFootprints(out _, cancel.Token));
        Assert.Throws<OperationCanceledException>(() => presentation.ReadFootprints(out _, cancel.Token));
        await runtime.DeleteConversationTreeAsync(chat);
        foreach (string path in new[] { image, tool, video }) Assert.False(File.Exists(path), path);
        foreach (string path in new[] { unused, external, draft, shared, queued }) Assert.True(File.Exists(path), path);
        await runtime.DeleteConversationTreeAsync(Assert.Single(runtime.Store.ReadConversations()));
        Assert.False(File.Exists(draft));
        Assert.False(File.Exists(shared));
        Assert.True(File.Exists(unused));
    }

    [Fact]
    public async Task DeletionDuringImagePreparationPreventsLatePublicationAndReclaimsPreparedArtifacts()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async (source, directory, token) =>
        {
            entered.SetResult(source);
            await finish.Task.WaitAsync(token);
            string ready = Path.Combine(directory, "ready.png");
            File.Copy(source, ready);
            return new(ready, "ready.png", 1, 1);
        });
        using var image = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync(chat.Id, "sample.png", image, Token);
        string staged = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(chat.Id));
        Assert.True(File.Exists(staged));
        runtime.ComposerDraftChanged += owner => { if (owner == chat.Id) completed.TrySetResult(); };
        finish.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(File.Exists(staged));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(staged)!, "ready.png")));
        Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(chat.Id));
    }

    private sealed class DelayedUpload : MemoryStream
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return 0;
        }
    }

    private sealed class FinishingUpload : MemoryStream
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var cancellation = cancellationToken.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            await Resume.Task;
            return 0;
        }
    }

    [Fact]
    public async Task CloseRefusesMoreUploadsAndWaitsForTheInflightCopyToReleaseItsFiles()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.ConfigureImagePreparer((_, _, _) => throw new InvalidOperationException("unexpected image preparation"));
        using var upload = new FinishingUpload();
        var copying = runtime.AddComposerImageAsync("new-chat", "upload.png", upload, Token);
        await upload.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var closing = runtime.DisposeAsync().AsTask();
        try
        {
            await upload.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
            Assert.False(closing.IsCompleted);
            using var next = new MemoryStream([1, 2]);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                runtime.AddComposerImageAsync("new-chat", "next.png", next, Token));
        }
        finally { upload.Resume.SetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copying);
        await closing.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(paths.Root, "media", "drafts")));
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(ComposerDraft.Empty, reopened.ReadComposerDraft("new-chat"));
    }

    [Fact]
    public async Task UploadCannotAttachToAReimportedConversation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        runtime.ConfigureImagePreparer((_, _, _) => throw new InvalidOperationException("unexpected image preparation"));
        using var upload = new DelayedUpload();
        var pending = runtime.AddComposerImageAsync(chat.Id, "late.png", upload, Token);
        await upload.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Equal(chat.Id, (await Import(runtime)).Id);
        upload.Resume.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(chat.Id));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(runtime.Paths.Root, "media", "drafts"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("retry")]
    [InlineData("pdf")]
    [InlineData("video")]
    public async Task StaleMediaActionsCannotRecreateADeletedDraft(string operation)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        await runtime.DeleteConversationTreeAsync(chat);
        int updates = 0;
        runtime.ComposerDraftChanged += owner => { if (owner == chat.Id) updates++; };
        switch (operation)
        {
            case "remove": runtime.RemoveComposerImage(chat.Id, "gone"); break;
            case "retry": runtime.RetryComposerImage(chat.Id, "gone"); break;
            case "pdf": runtime.SelectComposerPdfPages(chat.Id, "gone", [0]); break;
            case "video": await runtime.SelectComposerVideoFramesAsync(chat.Id, "gone", 2, 1000, Token); break;
        }
        Assert.Equal(ComposerDraft.Empty, runtime.ReadComposerDraft(chat.Id));
        Assert.Equal(0, updates);
    }

    [Fact]
    public async Task LatePreparationCannotReplaceAnAttachmentWithReusedIdsAfterReimport()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async (source, directory, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            throw new InvalidDataException("old preparation");
        });
        using var image = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync(chat.Id, "test.png", image, Token);
        await entered.Task.WaitAsync(Token);
        var old = Assert.Single(runtime.ReadComposerDraft(chat.Id).Attachments);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Equal(chat.Id, (await Import(runtime)).Id);
        var replacement = old with { FileName = "replacement.png", StagedPath = "replacement", State = "ready" };
        var before = runtime.Store.UpdateComposerDraft(chat.Id, draft => draft with { Attachments = [replacement] });
        runtime.ComposerDraftChanged += owner => { if (owner == chat.Id) completed.TrySetResult(); };
        release.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var current = runtime.ReadComposerDraft(chat.Id);
        Assert.Equal(before.Revision, current.Revision);
        Assert.Equal(replacement, Assert.Single(current.Attachments));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedAttachmentIdsKeepIndependentPreparationAfterReimport(bool sameSource)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        runtime.ConfigureImagePreparer(async (path, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                oldStarted.SetResult();
                await release.Task.WaitAsync(token);
                throw new IOException("old failure");
            }
            nextStarted.TrySetResult();
            await finishNext.Task.WaitAsync(token);
            return new PreparedDraftImage(path, "next.png", 1, 1);
        });
        using var bytes = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync(chat.Id, "first.png", bytes, Token);
        await oldStarted.Task.WaitAsync(Token);
        var original = Assert.Single(runtime.ReadComposerDraft(chat.Id).Attachments);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Equal(chat.Id, (await Import(runtime)).Id);
        var next = original with { FileName = "next.png", StagedPath = sameSource
            ? original.StagedPath : Path.Combine(runtime.Paths.Root, "next.png") };
        runtime.Store.UpdateComposerDraft(chat.Id, draft => draft with { Attachments = [next] });
        runtime.ComposerDraftChanged += owner =>
        {
            if (owner == chat.Id && runtime.ReadComposerDraft(chat.Id).Attachments.Single().State == "ready")
                completed.TrySetResult();
        };
        runtime.OpenComposerDraft(chat.Id);
        runtime.OpenComposerDraft(chat.Id);
        if (sameSource) Assert.False(nextStarted.Task.IsCompleted);
        else await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        release.SetResult();
        finishNext.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        var prepared = Assert.Single(runtime.ReadComposerDraft(chat.Id).Attachments);
        Assert.Equal("ready", prepared.State);
        Assert.Equal(next.StagedPath, prepared.Path);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FrozenInputCannotTargetAReimportedChatWithIdenticalDraftData()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        runtime.WriteComposerText(chat.Id, "original");
        var frozen = runtime.FreezeComposerInput(chat.Id);
        await runtime.DeleteConversationTreeAsync(chat);
        Assert.Equal(chat.Id, (await Import(runtime)).Id);
        var next = runtime.WriteComposerText(chat.Id, "original");
        Assert.Equal(next.TextRevision, frozen.TextRevision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(frozen, chat.Id,
            new(new Uri("http://127.0.0.1:1"), "model"), Token, () => Assert.Fail("Superseded owner reached admission.")));
        Assert.Equal("original", runtime.ReadComposerDraft(chat.Id).Text);
    }

    [Fact]
    public async Task FailedDeleteLeavesMediaAndDraftEpochIntact()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var chat = await Import(runtime);
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "media")).FullName, "draft.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        runtime.Store.UpdateComposerDraft(chat.Id, draft => draft with
        {
            Attachments = [new("file", "draft.png", path, path, "ready")]
        });
        long epoch = runtime.Store.CaptureDraftEpoch(chat.Id);
        using var db = SqliteStorageSchemaTests.Open(runtime.Paths.Database);
        SqliteStorageSchemaTests.Sql(db, """
            CREATE TRIGGER prevent_delete BEFORE DELETE ON conversations BEGIN SELECT RAISE(ABORT,'abort deletion'); END;
            """);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => runtime.Store.DeleteConversation(chat));
        Assert.True(File.Exists(path));
        Assert.NotNull(runtime.TryWriteComposerText(chat.Id, "still valid", epoch, token: TestContext.Current.CancellationToken));
        Assert.Single(runtime.ReadComposerDraft(chat.Id).Attachments);
        SqliteStorageSchemaTests.Sql(db, "DROP TRIGGER prevent_delete");
    }
}
