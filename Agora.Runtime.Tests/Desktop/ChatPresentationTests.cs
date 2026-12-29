using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;

namespace Agora.Runtime.Tests;

public sealed class ChatPresentationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Pair = new('a', 64);

    [Fact]
    public async Task OneReadPerBurstPreservesFollowUpDuringReadAndDeferral()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        int reads = 0;
        using var page = new ChatPresentation(runtime, () => Interlocked.Increment(ref reads), () => { }, _ => { });
        page.Select("current");
        Parallel.For(0, 1000, _ => page.Invalidate("current"));
        Assert.Equal(1, reads);
        Assert.True(page.TakeChanges("current", out var only));
        Assert.True(only);
        Parallel.For(0, 1000, i => page.Invalidate(i % 2 == 0 ? "other" : "current"));
        Assert.Equal(1, reads);
        page.EndRead(deferred: true);
        page.Resume();
        page.Resume();
        Assert.Equal(2, reads);
        Assert.True(page.TakeChanges("current", out only));
        Assert.False(only);
        page.Invalidate("other");
        page.EndRead(deferred: false);
        Assert.Equal(3, reads);
        page.Dispose();
        page.Invalidate("other");
        page.Resume();
        Assert.False(page.TakeChanges("current", out _));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task LiveReadOmitsCatalogButSettlementPublishesTheSameTerminalGraphAndDrawer()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        int reads = 0;
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var page = new ChatPresentation(runtime, () =>
        {
            Interlocked.Increment(ref reads);
            notified.TrySetResult();
        }, () => { }, _ => { });
        page.Select("c");
        Send(runtime.Store, "c", "a", settle: false);
        await notified.Task.WaitAsync(Token);
        Assert.Equal(1, reads);
        var live = await page.ReadAsync("c", liveOnly: true);
        Assert.Null(live.Catalog);
        Assert.True(Assert.Single(live.Graph!.Runs).IsLive);
        var input = new RunEffectIdentity("c", 1, "arun", 0, "input");
        Assert.True(runtime.Store.FinishRun(input, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint("aanswer", StoredMessageStatus.Success, new JsonObjectPayload("""{"text":"done"}"""))], 3, false));
        var final = await page.ReadAsync("c", liveOnly: true);
        var expected = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(expected.Messages, final.Graph!.Messages);
        Assert.Equal(expected.Runs, final.Graph.Runs);
        Assert.Equal(expected.MessageSelections, final.Graph.MessageSelections);
        Assert.Equal(expected.Conversation, Assert.Single(final.Catalog!.Chats));
        Assert.Equal(expected.Conversation, final.Catalog.Find("c"));
        Assert.False(final.Catalog.FamilyActive("c"));
        page.Dispose();
        int before = reads;
        Send(runtime.Store, "d", "b");
        Assert.Equal(before, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadWaitingOnStorageCannotAcknowledgeAfterReselectionOrClose(bool close)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var page = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        page.Select("c");
        var store = runtime.Store;
        Send(store, "c", "a", settle: false);
        var input = new RunEffectIdentity("c", 1, "arun", 0, "input");
        Assert.True(store.FinishRun(input, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint("aanswer", StoredMessageStatus.Success, JsonObjectPayload.Empty)], 3, true));
        var shown = store.ReadSnapshot("c")!.Conversation;
        Assert.True(shown.HasUnreadGeneration);

        // Hold the real write gate until the original presentation has gone away.
        // No task waits inside this edit and no timing assumption is needed.
        Task acknowledgement = Task.CompletedTask;
        store.UpdateComposerDraft("barrier", draft =>
        {
            acknowledgement = page.MarkReadAsync(shown);
            if (close) page.Dispose();
            else
            {
                page.Select("other");
                page.Select(shown.Id);
            }
            return draft;
        });
        await acknowledgement.WaitAsync(Token);
        Assert.Equal(shown, store.ReadSnapshot(shown.Id)!.Conversation);
        await page.MarkReadAsync(shown).WaitAsync(Token);
        var current = store.ReadSnapshot(shown.Id)!.Conversation;
        Assert.Equal(close, current.HasUnreadGeneration);
        Assert.Equal(shown.DataChangedAt, current.DataChangedAt);
    }

    [Fact]
    public async Task RecoveryOwnsFirstMountAndDiscardedSelectionCannotPublishOldPatch()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        int reads = 0, patches = 0;
        using var page = new ChatPresentation(runtime, () => reads++, () => patches++, _ => { });
        page.Select("a");
        var hold = page.HoldRefresh();
        page.Invalidate("a");
        Assert.Equal(0, reads);
        var patch = new StreamingCheckpointUpdate("a", "msg", StoredMessageStatus.Sending, JsonObjectPayload.Empty);
        page.Checkpoint(patch);
        page.Checkpoint(patch);
        Assert.Equal(1, patches);
        page.Select("b");
        page.Checkpoint(patch);
        page.Select("a");
        Assert.Null(page.TakePatch());
        hold.Dispose();
        hold.Dispose();
        Assert.Equal(1, reads);
        Assert.True(page.TakeChanges("a", out _));
        page.EndRead(false);
        page.Checkpoint(patch);
        Assert.Same(patch, page.TakePatch());
        page.Dispose();
        page.Checkpoint(patch);
        Assert.Null(page.TakePatch());
        Assert.Equal(2, patches);
    }

    [Fact]
    public void CatalogKeepsAgentsInCreationOrderAndIdentifiesOnlyActiveFamilies()
    {
        var child = new JsonObjectPayload("""{"origin":"subagent","parentConversationId":"b"}""");
        var catalog = new ChatCatalog([new("b", "B", null, 5, 3), new("child2", "", null, 2, 2, payload: child),
            new("a", "A", null, 5, 1), new("child1", "", null, 4, 4, payload: child), new("c", "C", null, 10, 1)],
            new HashSet<string> { "child1", "a" });
        Assert.Equal(["c", "a", "b"], catalog.Chats.Select(chat => chat.Id));
        Assert.Equal(["child2", "child1"], catalog.Agents.Select(chat => chat.Id));
        Assert.Null(catalog.Find("child2"));
        Assert.True(catalog.FamilyActive("a"));
        Assert.True(catalog.FamilyActive("b"));
        Assert.False(catalog.Generating.Contains("b"));
        Assert.False(catalog.FamilyActive("c"));
    }

    [Fact]
    public async Task ConfirmationCannotDeleteAfterSamePairRegrantOrNewShare()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var page = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        var store = runtime.Store;
        Send(store, "c", "a");
        var graph = store.ReadSnapshot("c")!;
        var target = graph.Messages.Single(m => m.Role == StoredMessageRole.Model);
        var local = await page.ConfirmRemovalAsync(graph, false);
        store.ConfigureNewChatSync(new NewChatPolicy(Pair, "device", true, false));
        string oldRoot = store.ShareSync(Pair, "c");
        await Assert.ThrowsAsync<SyncScopeChangedException>(() =>
            runtime.Branches.DeleteAsync("c", target, graph.MessageSelections, Token, confirmation: local));
        var shared = await page.ConfirmRemovalAsync(graph, true);
        Assert.Equal(oldRoot, shared.Root);
        store.UnshareSync(Pair, "c");
        string currentRoot = store.ShareSync(Pair, "c");
        Assert.NotEqual(oldRoot, currentRoot);
        var first = graph.Messages.Single(m => m.ParentId == null);
        await Assert.ThrowsAsync<SyncScopeChangedException>(() =>
            runtime.Branches.DeleteAsync("c", first, graph.MessageSelections, Token, confirmation: shared));
        await Assert.ThrowsAsync<SyncScopeChangedException>(() =>
            runtime.Branches.DeleteAsync("c", target, graph.MessageSelections, Token, confirmation: shared));
        Assert.Equal(graph.Messages, store.ReadSnapshot("c")!.Messages);
        Assert.Equal(currentRoot, store.ActiveSyncRoot(Pair, "c"));
        var revised = await page.ConfirmRemovalAsync(graph, true);
        Assert.True(await runtime.Branches.DeleteAsync("c", target, graph.MessageSelections, Token, confirmation: revised));
        Assert.Equal("auser", Assert.Single(store.ReadSnapshot("c")!.Messages).Id);
    }

    [Fact]
    public async Task NewDescendantCannotBeDeletedUsingAnOldConfirmation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var page = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        var store = runtime.Store;
        Send(store, "c", "a");
        var graph = store.ReadSnapshot("c")!;
        var confirmation = await page.ConfirmRemovalAsync(graph, false);
        Send(store, "c", "b", "aanswer", "arun");
        var current = store.ReadSnapshot("c")!;
        var root = graph.Messages.Single(m => m.ParentId == null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.Branches.DeleteAsync("c", root, current.MessageSelections, Token, confirmation: confirmation));
        Assert.Equal(current.Messages, store.ReadSnapshot("c")!.Messages);
        var revised = await page.ConfirmRemovalAsync(current, false);
        Assert.True(await runtime.Branches.DeleteAsync("c", root, current.MessageSelections, Token, confirmation: revised));
        Assert.Null(store.ReadSnapshot("c"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterKeystrokesStayWithTheirEditorWhenAdmissionAndNavigationRace(bool navigate)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var original = new ComposerSession(runtime, "new-chat");
        original.Open();
        original.Edit("first");
        var frozen = await original.FreezeAsync();
        using var release = new ManualResetEventSlim();
        var committing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = original.SubmitAsync(frozen, "created", new(server.Endpoint, "model"), Token, () =>
        {
            committing.SetResult();
            release.Wait(Token);
        });
        try
        {
            await committing.Task.WaitAsync(Token);
            if (navigate) original.Detach();
            var selected = navigate ? new ComposerSession(runtime, "new-chat") : original;
            if (navigate) selected.Open();
            selected.Edit("next");
            Assert.Equal("next", (await selected.FreezeAsync()).Text);
            if (navigate) original.Edit("late edit");
        }
        finally { release.Set(); }
        var receipt = await send.WaitAsync(Token);
        Assert.Equal(navigate ? null : "created", await original.AfterAdmissionAsync("created"));
        Assert.True((await receipt.Run!.Completion.WaitAsync(Token)).Persisted);
        Assert.Equal("next", runtime.ReadComposerDraft(navigate ? "new-chat" : "created").Text);
        Assert.Empty(runtime.ReadComposerDraft(navigate ? "created" : "new-chat").Text);
        Assert.Equal("first", runtime.Store.ReadSnapshot("created")!.Messages.Single(m =>
            m.Role == StoredMessageRole.User).Payload.Element.GetProperty("text").GetString());
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task UnreadableDraftCannotReceiveEditsOrFreezeThePriorOwnersInput()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var previous = new ComposerSession(runtime, "new-chat");
        previous.Open();
        previous.Edit("prior");
        await previous.FreezeAsync();
        previous.Detach();
        var failed = new ComposerSession(runtime, " ");
        Assert.Throws<ArgumentException>(failed.Open);
        failed.Edit("not admitted");
        Assert.False(failed.Current);
        Assert.False(await failed.RefreshAsync());
        Assert.Empty(failed.Draft.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(failed.FreezeAsync);
        Assert.Equal("prior", runtime.ReadComposerDraft(previous.Owner).Text);
    }

    [Fact]
    public async Task RetiredMediaDialogCannotEditReopenedDraftOrRemoveConfirmedPages()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var selecting = new DraftAttachment("file", "doc.pdf", "doc", null, "selecting",
            Type: "pdf", Previews: ["first", "second"], PageCount: 2);
        var before = runtime.Store.UpdateComposerDraft("new-chat", d => d with { Text = "keep", Attachments = [selecting] });
        var original = new ComposerSession(runtime, "new-chat");
        original.Open();
        original.Detach();
        var current = new ComposerSession(runtime, "new-chat");
        current.Open();
        original.Remove(selecting);
        Assert.False(original.SelectPdf(selecting, [1]));
        Assert.Equal(before.Revision, runtime.ReadComposerDraft(current.Owner).Revision);
        Assert.True(current.SelectPdf(selecting, [1]));
        current.Remove(selecting);
        Assert.False(current.SelectPdf(selecting, [0]));
        var after = runtime.ReadComposerDraft(current.Owner);
        Assert.Equal("keep", after.Text);
        Assert.Equal(before.Revision + 1, after.Revision);
        var ready = Assert.Single(after.Attachments);
        Assert.Equal("second", ready.Path);
        current.Remove(ready);
        Assert.Empty(runtime.ReadComposerDraft(current.Owner).Attachments);
    }

    [Theory]
    [InlineData("ready", "stage", true)]
    [InlineData("failed", "stage", true)]
    [InlineData("ready", "replacement", false)]
    public async Task RemoveFromProcessingTileHonorsCompletedPreparationBeforeRefresh(string state, string source, bool removed)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var pending = new DraftAttachment("image", "image.png", "stage", null, "processing");
        runtime.Store.UpdateComposerDraft("new-chat", draft => draft with { Attachments = [pending] });
        var editor = new ComposerSession(runtime, "new-chat");
        editor.Open();
        var prepared = pending with { State = state, StagedPath = source, Path = state == "ready" ? "image" : null };
        runtime.Store.UpdateComposerDraft(editor.Owner, draft => draft with { Attachments = [prepared] });
        editor.Remove(Assert.Single(editor.Draft.Attachments));
        var current = runtime.ReadComposerDraft(editor.Owner);
        if (removed) Assert.Empty(current.Attachments);
        else Assert.Equal(prepared, Assert.Single(current.Attachments));
    }

    [Fact]
    public async Task ActiveMediaDialogCancelsOnlyItsOwnAttachment()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var selecting = new DraftAttachment("old", "doc.pdf", "file", null, "selecting", Type: "pdf");
        runtime.Store.UpdateComposerDraft("new-chat", d => d with { Attachments = [selecting] });
        var editor = new ComposerSession(runtime, "new-chat");
        editor.Open();
        var other = new DraftAttachment("other", "other.txt", "new", "new", "ready", Type: "file");
        runtime.Store.UpdateComposerDraft("new-chat", d => d with { Text = "later", Attachments = [selecting, other] });
        editor.Remove(selecting);
        var current = runtime.ReadComposerDraft(editor.Owner);
        Assert.Equal("later", current.Text);
        Assert.Equal(other, Assert.Single(current.Attachments));
    }

    [Fact]
    public async Task CancelledOrDetachedEditorCannotStartANewSubmission()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var editor = new ComposerSession(runtime, "new-chat");
        editor.Open();
        editor.Edit("local");
        var frozen = await editor.FreezeAsync();
        var model = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/"), "model");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.SubmitAsync(
            frozen, "c", model, stop.Token, () => Assert.Fail("Cancelled submission was admitted.")));
        editor.Detach();
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.SubmitAsync(
            frozen, "c", model, Token, () => Assert.Fail("Detached editor was admitted.")));
        Assert.False(await editor.RefreshAsync());
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Equal("local", runtime.ReadComposerDraft("new-chat").Text);
    }

    [Fact]
    public async Task QueueBurstsReadOnceAndStaleStopCannotTargetTheNextGeneration()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var session = runtime.Host.OpenConversation("q");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendAsync(new DirectSendRequest(
            "q", new JsonObjectPayload("""{"text":"question"}"""), "model",
            newConversation: new StoredConversation("q", "Test", "model", 1, 1), conversationModelId: "model"), async context =>
        {
            entered.SetResult();
            await wait.Task.WaitAsync(context.CancellationToken);
            return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, JsonObjectPayload.Empty);
        }, Token);
        await entered.Task.WaitAsync(Token);
        int signals = 0;
        using var queue = new ComposerQueueWatch(runtime, "q", _ => Interlocked.Increment(ref signals));
        for (int i = 0; i < 8; i++)
        {
            var receipt = await session.SendOrQueueAsync(new JsonObjectPayload("""{"text":"queued"}"""),
                _ => throw new InvalidOperationException("Unexpected send"), _ => throw new InvalidOperationException(), Token);
            Assert.True(receipt.Queued);
        }
        Assert.Equal(1, signals);
        var rows = (await queue.ReadAsync())!.Items!;
        Assert.Equal(8, rows.Length);
        Assert.True(queue.HasItems);
        foreach (var item in rows) await queue.RemoveAsync(item.Id);
        Assert.Equal(2, signals);
        Assert.Empty((await queue.ReadAsync())!.Items!);
        await queue.StopAsync("earlier-run");
        Assert.False(first!.Completion.IsCompleted);
        queue.Dispose();
        await queue.StopAsync(first.Identity.RunId!);
        Assert.False(first.Completion.IsCompleted);
        using var current = new ComposerQueueWatch(runtime, "q", _ => { });
        await current.StopAsync(first.Identity.RunId!).WaitAsync(Token);
        Assert.Equal(RunStatus.Stopped, (await first.Completion.WaitAsync(Token)).Status);
        Assert.Equal(2, signals);
    }

    [Fact]
    public async Task ActionTargetsAndSelectedMessagesAgreeWithProductionTraversalAfterSwitch()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var store = runtime.Store;
        Send(store, "c", "a");
        Send(store, "c", "b");
        var graph = store.ReadSnapshot("c")!;
        var selected = graph.Messages.Single(m => m.Id == "buser");
        Assert.True(await runtime.Branches.SelectAsync("c", selected, "auser", graph.MessageSelections, Token));
        var switched = store.ReadSnapshot("c")!;
        Assert.Equal(graph.Messages, switched.Messages);
        Assert.Equal(graph.Runs, switched.Runs);
        foreach (var snapshot in new[] { graph, switched })
        {
            var page = new ChatPath(snapshot);
            Assert.Equal(DesktopRuntime.SelectedMessages(snapshot), page.Selected);
            Assert.Equal(page.Selected.Where(DesktopRuntime.IsVisibleMessage), page.Visible);
            foreach (var row in page.Visible)
                Assert.Equal(ChatPath.MessageActionAnchor(snapshot, row), page.ActionAnchor(row));
            var elsewhere = snapshot.Messages.Except(page.Selected).First();
            Assert.Null(page.ActionAnchor(elsewhere));
        }
    }

    [Fact]
    public void DeepForkIncludesEveryAncestorWithoutRecursionOrReusingSourceIds()
    {
        const int count = 10000;
        var runs = Enumerable.Range(0, count).Select(i =>
            new StoredRun($"r{i}", "c", i == 0 ? null : $"r{i - 1}", RunStatus.Completed, 0, i, i,
                endedAt: i, endReason: RunEndReason.ModelCompleted)).ToArray();
        // Only the leaf owns visible output. Every older generation is an ancestor.
        var leaf = new StoredMessage("input", "c", null, runs[^1].Id, 0,
            StoredMessageRole.User, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload("""{"text":"kept"}"""));
        var graph = new DurableGraphSnapshot(new("c", "source", "model", 0, 1), runs, [leaf], [], []);
        var fork = ConversationFork.Build(graph, null);
        Assert.NotEqual("c", fork.Conversation.Id);
        Assert.Equal(count, fork.Runs.Count);
        Assert.Equal(count, fork.Runs.Select(run => run.Id).Distinct().Count());
        string? parent = null;
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(parent, fork.Runs[i].ParentRunId);
            Assert.Equal(i, fork.Runs[i].StartedAt);
            Assert.Equal(new BranchSelection(parent, fork.Runs[i].Id), fork.RunSelections[i]);
            parent = fork.Runs[i].Id;
        }
        var input = Assert.Single(fork.Messages);
        Assert.Equal(parent, input.RunId);
        Assert.NotEqual(leaf.Id, input.Id);
        Assert.Equal(leaf.Payload, input.Payload);
        Assert.Equal(new BranchSelection(null, input.Id), Assert.Single(fork.MessageSelections));
    }

    [Fact]
    public async Task StreamingPatchKeepsVisibleSelectionAndCannotReplaceTerminalRows()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Send(runtime.Store, "c", "a", settle: false);
        var before = new ChatPath(runtime.Store.ReadSnapshot("c")!);
        var update = new StreamingCheckpointUpdate("c", "aanswer", StoredMessageStatus.Sending,
            new JsonObjectPayload("""{"text":"streaming"}"""));
        var current = before.Patch(update, out var merged)!;
        Assert.Equal("streaming", merged!.Payload.Element.GetProperty("text").GetString());
        Assert.Equal(DesktopRuntime.SelectedMessages(current.Graph), current.Selected);
        Assert.Equal(current.Selected.Where(DesktopRuntime.IsVisibleMessage), current.Visible);
        Assert.NotEqual(before.Selected.Last(), current.Selected.Last());
        Assert.Same(before.Selected.First(), current.Selected.First());
        Assert.Equal(before.Graph.MessageSelections, current.Graph.MessageSelections);
        Assert.Null(before.Patch(update with { ConversationId = "other" }, out _));
        Assert.Null(before.Patch(update with { MessageId = "auser" }, out _));
    }

    [Fact]
    public async Task RegrantAfterConfirmationButBeforeWriteFailsInTheStorageTransaction()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var page = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        var store = runtime.Store;
        Send(store, "c", "a");
        var before = store.ReadSnapshot("c")!;
        store.ConfigureNewChatSync(new NewChatPolicy(Pair, "phone", true, false));
        string initial = store.ShareSync(Pair, "c");
        var confirmation = await page.ConfirmRemovalAsync(before, shared: true);
        var reviewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = Task.Run(async () =>
        {
            confirmation.Verify("c", before.Messages, before.Runs);
            reviewed.SetResult();
            await proceed.Task.WaitAsync(Token);
            return store.DeleteMessageBranch("c", before.Messages.Single(row => row.Id == "aanswer"),
                before.MessageSelections, 4, confirmation);
        }, Token);
        await reviewed.Task.WaitAsync(Token);
        try
        {
            store.UnshareSync(Pair, "c");
            Assert.NotEqual(initial, store.ShareSync(Pair, "c"));
        }
        finally { proceed.SetResult(); }
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => write);
        Assert.Equal(before.Messages, store.ReadSnapshot("c")!.Messages);
        Assert.Equal(before.MessageSelections, store.ReadSnapshot("c")!.MessageSelections);
    }
}
