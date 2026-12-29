using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ComposerAdmissionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static OpenAiChatConfiguration Model => new(new Uri("http://127.0.0.1:1"), "model");
    private static DraftAttachment File(string source, string text) =>
        new("shared", "notes.txt", source, source, "ready", Type: "file", Text: text);

    private static ComposerDraft Put(DesktopRuntime runtime, string path, string content) =>
        runtime.Store.UpdateComposerDraft("c", draft => draft with { Text = content, Attachments = [File(path, content)] });

    [Fact]
    public async Task FreezeRejectsAnAttachmentReplacedAfterTheEditorTap()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Put(runtime, "original", "text");
        var editor = new ComposerSession(runtime, "c");
        editor.Open();
        Put(runtime, "replacement", "text");
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.FreezeAsync());
    }

    [Theory]
    [InlineData("replacement", "sent")]
    [InlineData("original", "edited")]
    public async Task FrozenAttachmentCannotResolveToAnotherSourceOrContent(string source, string content)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Put(runtime, "original", "sent");
        var frozen = runtime.FreezeComposerInput("c");
        Put(runtime, source, content);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(frozen, "c", Model,
            Token, () => Assert.Fail("Prepared payload contains a replacement file.")));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Equal(File(source, content), Assert.Single(runtime.ReadComposerDraft("c").Attachments));
    }

    [Fact]
    public async Task InFlightPreparationCannotResolveToADifferentStagedSource()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async (path, _, token) =>
        {
            await finish.Task.WaitAsync(token);
            return new PreparedDraftImage(path, "image.png", 1, 1);
        });
        using var bytes = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync("c", "image.png", bytes, Token);
        var frozen = runtime.FreezeComposerInput("c");
        var pending = runtime.SendComposerInputAsync(frozen, "c", Model, Token,
            () => Assert.Fail("Prepared payload contains another image."));
        Assert.False(pending.IsCompleted);
        var replacement = Assert.Single(frozen.Attachments) with { State = "ready", Path = "other", StagedPath = "other" };
        runtime.Store.UpdateComposerDraft("c", draft => draft with { Attachments = [replacement] });
        finish.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(replacement, Assert.Single(runtime.ReadComposerDraft("c").Attachments));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
    }

    [Fact]
    public async Task RetryDuringAnOldImportKeepsTheNewPreparationOnTheSameSource()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        runtime.ConfigureImagePreparer(async (source, _, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
                throw new IOException("late failure");
            }
            return new PreparedDraftImage(source, "image.png", 1, 1);
        });
        using var bytes = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync("c", "image.png", bytes, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        var original = Assert.Single(runtime.ReadComposerDraft("c").Attachments);
        runtime.Store.UpdateComposerDraft("c", draft => draft with
        {
            Attachments = [original with { State = "failed", Error = "preview" }]
        });
        runtime.ComposerDraftChanged += owner =>
        {
            if (runtime.ReadComposerDraft(owner).Attachments.Single().State != "processing") completed.TrySetResult();
        };
        runtime.RetryComposerImage("c", original.Id);
        runtime.OpenComposerDraft("c");
        Assert.Equal(1, Volatile.Read(ref attempts));
        release.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        var ready = Assert.Single(runtime.ReadComposerDraft("c").Attachments);
        Assert.Equal("ready", ready.State);
        Assert.Equal(original.StagedPath, ready.Path);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CloseCancelsWaitingSendAndLeavesALatePreparationDormantForReopen()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.ConfigureImagePreparer(async (source, _, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                running.TrySetResult();
                await finish.Task;
                return new PreparedDraftImage(source, "image.png", 1, 1);
            });
            using var bytes = new MemoryStream([1, 2, 3]);
            await runtime.AddComposerImageAsync("c", "image.png", bytes, Token);
            await running.Task.WaitAsync(Token);
            var sending = runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", Model, Token,
                () => Assert.Fail("Application exit admitted a new send."));
            var closing = runtime.DisposeAsync().AsTask();
            try
            {
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
                Assert.False(closing.IsCompleted);
            }
            finally { finish.TrySetResult(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            await closing.WaitAsync(Token);
        }
        await using var reopened = new DesktopRuntime(paths);
        var dormant = Assert.Single(reopened.ReadComposerDraft("c").Attachments);
        Assert.Equal("processing", dormant.State);
        Assert.True(System.IO.File.Exists(dormant.StagedPath));
        Assert.Null(reopened.Store.ReadSnapshot("c"));
    }

    [Fact]
    public async Task ReplacementImmediatelyBeforeTheDirectCommitRollsBackTheEntireGraph()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Put(runtime, "original", "sent");
        var mailbox = runtime.Host.OpenConversation("c");
        mailbox.BeforeAdmissionCommit = () => Put(runtime, "replacement", "later");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", Model, Token));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Equal(File("replacement", "later"), Assert.Single(runtime.ReadComposerDraft("c").Attachments));
    }

    [Fact]
    public async Task VoiceSubmissionRejectsAttachmentChangedJustBeforeAdmission()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var selected = File("original", "contents");
        runtime.Store.UpdateComposerDraft("c", draft => draft with { Attachments = [selected] });
        runtime.Host.OpenConversation("c").BeforeAdmissionCommit = () =>
            runtime.Store.UpdateComposerDraft("c", draft => draft with { Attachments = [selected, selected with { Id = "second" }] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(
            runtime.FreezeComposerInput("c"), "c", Model, Token, voice: new VoiceTurnInput("hello", null)));
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Equal(2, runtime.ReadComposerDraft("c").Attachments.Count);
    }

    [Fact]
    public async Task SuccessfulCommitCanCreateTheNextDraftEvenIfTheCallbackFails()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            Put(runtime, "original", "sent");
            var mailbox = runtime.Host.OpenConversation("c");
            mailbox.AfterAdmissionCommit = () =>
            {
                Put(runtime, "replacement", "later");
                throw new IOException("lost post-commit acknowledgement");
            };
            var receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", Model, Token);
            Assert.True(await receipt.Run!.Acceptance.WaitAsync(Token));
            await receipt.Run.Completion.WaitAsync(Token);
        }
        await using var reopened = new DesktopRuntime(paths);
        var draft = reopened.ReadComposerDraft("c");
        Assert.Equal("later", draft.Text);
        Assert.Equal(File("replacement", "later"), Assert.Single(draft.Attachments));
        var user = Assert.Single(reopened.Store.ReadSnapshot("c")!.Messages, item => item.Role == StoredMessageRole.User);
        Assert.Contains("sent", user.Payload.Json);
        Assert.DoesNotContain("later", user.Payload.Json);
    }

    private static async Task<ExecutionRun> StartBlockedRun(ConversationRuntime mailbox, Task release)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = await mailbox.SendAsync(new DirectSendRequest(
            "c", new JsonObjectPayload("""{"text":"question"}"""), "model",
            newConversation: new StoredConversation("c", "Test", "model", 1, 1), conversationModelId: "model"), async context =>
        {
            entered.SetResult();
            await release.WaitAsync(context.CancellationToken);
            return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, JsonObjectPayload.Empty);
        }, Token);
        await entered.Task.WaitAsync(Token);
        return run!;
    }

    [Theory]
    [InlineData("rating")]
    [InlineData("queue")]
    [InlineData("draft")]
    public async Task AcceptedQueueKeepsReceiptAndNotifiesOtherViewsAfterAncillaryFailure(string failure)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var mailbox = runtime.Host.OpenConversation("c");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await StartBlockedRun(mailbox, release.Task);
        runtime.Settings.Update(root => root["totalMessagesSent"] = 1);
        var path = runtime.Paths.Settings;
        var attributes = System.IO.File.GetAttributes(path);
        int shown = 0, cleared = 0;
        static void BrokenQueue() => throw new InvalidOperationException();
        static void BrokenDraft(string owner) => throw new InvalidOperationException();
        void Show() => shown++;
        void Clear(string owner) { if (owner == "c") cleared++; }
        try
        {
            Put(runtime, "p1", "x1");
            if (failure == "rating") System.IO.File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
            if (failure == "queue") mailbox.QueueChanged += BrokenQueue;
            if (failure == "draft") runtime.ComposerDraftChanged += BrokenDraft;
            mailbox.QueueChanged += Show;
            runtime.ComposerDraftChanged += Clear;
            var receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", Model, Token);
            Assert.True(receipt.Queued);
            var item = Assert.Single(await mailbox.ReadQueueAsync());
            Assert.Equal(receipt.QueueId, item.Id);
            Assert.Equal("x1", item.Text);
            Assert.Equal(1, item.AttachmentCount);
            var draft = runtime.ReadComposerDraft("c");
            Assert.Empty(draft.Attachments);
            Assert.Equal("", draft.Text);
            Assert.Equal(1, shown);
            Assert.Equal(1, cleared);
            Assert.Equal(failure == "rating" ? 1 : 2, runtime.TotalMessagesSent());
        }
        finally
        {
            mailbox.QueueChanged -= BrokenQueue;
            mailbox.QueueChanged -= Show;
            runtime.ComposerDraftChanged -= BrokenDraft;
            runtime.ComposerDraftChanged -= Clear;
            if (failure == "rating") System.IO.File.SetAttributes(path, attributes);
            foreach (var item in await mailbox.ReadQueueAsync()) await mailbox.RemoveQueuedAsync(item.Id);
            release.TrySetResult();
            await first.Completion.WaitAsync(Token);
        }
    }

    [Fact]
    public async Task FailedQueueCommitDoesNotPublishOrDiscardTheDraft()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            var mailbox = runtime.Host.OpenConversation("c");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = await StartBlockedRun(mailbox, release.Task);
            try
            {
                Put(runtime, "original", "sent");
                using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
                    SqliteStorageSchemaTests.Sql(raw, """
                        CREATE TRIGGER draft_fail BEFORE UPDATE ON composer_drafts BEGIN SELECT RAISE(ABORT,'injected'); END
                        """);
                int notifications = 0;
                mailbox.QueueChanged += () => notifications++;
                await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
                    runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", Model, Token));
                Assert.Empty(await mailbox.ReadQueueAsync());
                Assert.Equal(0, notifications);
                using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
                    SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER draft_fail");
            }
            finally
            {
                release.TrySetResult();
                await first.Completion.WaitAsync(Token);
            }
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(File("original", "sent"), Assert.Single(reopened.ReadComposerDraft("c").Attachments));
        Assert.Single(reopened.Store.ReadSnapshot("c")!.Messages, item => item.Role == StoredMessageRole.User);
    }

    [Fact]
    public async Task QueuedRunUsesTheAcceptedPayloadAndDoesNotConsumeTheNextSameIdAttachment()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using (var runtime = new DesktopRuntime(paths))
        {
            var mailbox = runtime.Host.OpenConversation("c");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = await StartBlockedRun(mailbox, release.Task);
            try
            {
                Put(runtime, "original", "sent");
                void FailedObserver() => throw new IOException("detached observer");
                mailbox.QueueChanged += FailedObserver;
                var receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"),
                    "c", new(server.Endpoint, "model"), Token);
                mailbox.QueueChanged -= FailedObserver;
                Assert.True(receipt.Queued);
                Assert.Empty(runtime.ReadComposerDraft("c").Attachments);
                Put(runtime, "replacement", "later");
            }
            finally
            {
                release.TrySetResult();
                await first.Completion.WaitAsync(Token);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var request = await server.NextRequestAsync(timeout.Token);
            // The fixture signals when headers arrive, before writing its reply.
            // Leave the runtime alive until that response is durably settled.
            while (await mailbox.ReadStateAsync().WaitAsync(timeout.Token) is not RunState.Idle)
                await Task.Delay(5, timeout.Token);
            Assert.Contains("File: notes.txt ---\\nsent", request.Body);
            Assert.DoesNotContain("File: notes.txt ---\\nlater", request.Body);
            Assert.Empty(await mailbox.ReadQueueAsync());
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(File("replacement", "later"), Assert.Single(reopened.ReadComposerDraft("c").Attachments));
        Assert.Equal(2, reopened.Store.ReadSnapshot("c")!.Messages.Count(item => item.Role == StoredMessageRole.User));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueCommitValidatesBeforePublishingAndNeverConsumesAnObserversReplacement(bool beforeCommit)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var mailbox = runtime.Host.OpenConversation("c");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await StartBlockedRun(mailbox, release.Task);
        try
        {
            Put(runtime, "original", "sent");
            var frozen = runtime.FreezeComposerInput("c");
            ComposerDraft? seen = null;
            void Replace()
            {
                seen = runtime.ReadComposerDraft("c");
                Put(runtime, "replacement", "later");
            }
            if (beforeCommit)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.SendComposerInputAsync(frozen, "c", Model, Token, Replace));
                Assert.Empty(await mailbox.ReadQueueAsync());
            }
            else
            {
                mailbox.QueueChanged += Replace;
                SendReceipt receipt;
                try { receipt = await runtime.SendComposerInputAsync(frozen, "c", Model, Token); }
                finally { mailbox.QueueChanged -= Replace; }
                Assert.True(receipt.Queued);
                Assert.NotNull(seen);
                Assert.Empty(seen.Attachments);
                Assert.True(await mailbox.RemoveQueuedAsync(receipt.QueueId!));
            }
            var draft = runtime.ReadComposerDraft("c");
            Assert.Equal("later", draft.Text);
            Assert.Equal(File("replacement", "later"), Assert.Single(draft.Attachments));
        }
        finally
        {
            foreach (var pending in await mailbox.ReadQueueAsync()) await mailbox.RemoveQueuedAsync(pending.Id);
            release.TrySetResult();
            await first.Completion.WaitAsync(Token);
        }
    }
}
