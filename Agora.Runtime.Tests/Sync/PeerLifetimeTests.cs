using System.Text.Json;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerLifetimeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    // Synthetic persisted profile. No listener or phone connection is started.
    private static PeerSyncService Paired(DesktopRuntime runtime, StoreFixture chat)
    {
        var folder = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "test-sync"));
        var profile = new PeerProfile("127.0.0.1", [], [], [], [], [], [1, 2, 3],
            Wire.Pack(new object[] { new byte[32], new byte[32], new byte[32] }));
        File.WriteAllBytes(Path.Combine(folder.FullName, "device.v1"), runtime.LocalProtection.Protect(
            "peer/device.v1", JsonSerializer.SerializeToUtf8Bytes(profile), true));
        return new PeerSyncService(chat.Store, folder.FullName, runtime);
    }

    private static Task<string?> Download(PeerSyncService peer, string id, CancellationToken token) =>
        peer.Answers!.Pull(id, "clip.mp4", AnswerTransfers.Video, 0, token, fallback: true);

    [Fact]
    public async Task OldSwitchCannotReverseARevocationOrChangeANewerGrant()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var chat = new StoreFixture(runtime.Paths.Root);
        await using var peer = Paired(runtime, chat);
        var preference = chat.Store.NewChatSync;
        await peer.SetSyncNewChatsAsync(true, preference);
        await peer.SetSyncNewChatsAsync(false, chat.Store.NewChatSync);
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => peer.SetSyncNewChatsAsync(true, preference));
        Assert.False(peer.SyncNewChats);
        var pair = preference.Pair!;
        chat.Seed(pair);
        var id = chat.Local(pair).Conversation.Id;
        await peer.SetChatSyncAsync(pair, id, false);
        var paused = peer.ChatChoice(id);
        await peer.ChangeChatAsync(pair, paused);
        await peer.ChangeChatAsync(pair, peer.ChatChoice(id));
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => peer.ChangeChatAsync(pair, paused));
        Assert.False(peer.ChatChoice(id).Enabled);
        await peer.UnshareAsync(id);
        var stopped = peer.ChatChoice(id);
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => peer.ChangeChatAsync(pair, paused));
        Assert.Empty(peer.Shared());
        await peer.ChangeChatAsync(pair, stopped);
        var next = peer.ChatChoice(id);
        Assert.True(next.Enabled);
        Assert.NotEqual(paused.Root, next.Root);
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => peer.ChangeChatAsync(pair, paused, drawer: true));
        Assert.Equal(next, peer.ChatChoice(id));
        await peer.ChangeChatAsync(pair, next, drawer: true);
        await Assert.ThrowsAsync<SyncScopeChangedException>(() => peer.ChangeChatAsync(pair, stopped));
        Assert.Empty(peer.Shared());
    }

    [Fact]
    public async Task ResumeWaitsForTheRetiringListenerAndExitAwaitsCancellationCallbacks()
    {
        var listener = new PeerListener();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Start(async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await release.Task;
        });
        await started.Task.WaitAsync(Limit, Token);
        listener.Stop();
        await cancelled.Task.WaitAsync(Limit, Token);
        Assert.False(listener.Pending.IsCompleted);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Start(async token =>
        {
            next.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
        Assert.False(next.Task.IsCompleted);
        release.SetResult();
        await next.Task.WaitAsync(Limit, Token);
        listener.Stop();
        await listener.Pending.WaitAsync(Limit, Token);
        Assert.False(listener.Running);
    }

    [Fact]
    public async Task ImmediateResumeDoesNotAdoptAnOldViewerOrCancelAnotherConversation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var chat = new StoreFixture(runtime.Paths.Root);
        await using var peer = Paired(runtime, chat);
        var pair = chat.Store.NewChatSync.Pair!;
        var root = chat.Seed(pair);
        var other = chat.Seed(pair);
        string Chat(string grant) => chat.Store.SyncConversationId(pair, grant)!;
        string Message(string grant) => chat.Store.ReadSnapshot(Chat(grant))!.Messages
            .Single(row => row.Role == StoredMessageRole.Model).Id;
        var id = Chat(root);
        var message = Message(root);
        var first = Download(peer, message, Token);
        var original = Assert.Single(peer.Answers!.Page());
        var concurrent = Download(peer, Message(other), Token);
        await peer.SetChatSyncAsync(pair, id, false);
        await peer.SetChatSyncAsync(pair, id, true);
        var restarted = Download(peer, message, Token);
        Assert.Null(await first.WaitAsync(Limit, Token));
        Assert.False(original.Done.TrySetResult("late"));
        var requests = peer.Answers.Page();
        Assert.Equal(2, requests.Length);
        foreach (var entry in requests) entry.Done.SetResult(entry.Owner.Root);
        Assert.Equal(root, await restarted.WaitAsync(Limit, Token));
        Assert.Equal(other, await concurrent.WaitAsync(Limit, Token));
    }

    [Fact]
    public async Task CancellingOneViewerDoesNotRetireTheOtherViewersPendingMedia()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var chat = new StoreFixture(runtime.Paths.Root);
        using var peer = Paired(runtime, chat);
        string pair = chat.Store.NewChatSync.Pair!;
        chat.Seed(pair);
        string id = chat.Local(pair).Messages.Single(row => row.Role == StoredMessageRole.Model).Id;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = Download(peer, id, stop.Token);
        var second = Download(peer, id, Token);
        var request = Assert.Single(peer.Answers!.Page());
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Same(request, Assert.Single(peer.Answers.Page()));
        request.Done.SetResult("ready");
        Assert.Equal("ready", await second.WaitAsync(Limit, Token));
        Assert.Empty(peer.Answers.Page());
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("forget")]
    [InlineData("close")]
    [InlineData("device")]
    public async Task RevocationRetiresThePendingDownloadAndRejectsLateReceipt(string action)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var chat = new StoreFixture(runtime.Paths.Root);
        using var peer = Paired(runtime, chat);
        string pair = chat.Store.NewChatSync.Pair!;
        string root = chat.Seed(pair);
        var local = chat.Local(pair);
        string id = local.Messages.Single(row => row.Role == StoredMessageRole.Model).Id;
        var download = Download(peer, id, Token);
        var pending = Assert.Single(peer.Answers!.Page());
        switch (action)
        {
            case "pause": await peer.SetChatSyncAsync(pair, local.Conversation.Id, false); break;
            case "stop": await peer.UnshareAsync(local.Conversation.Id); break;
            case "forget": peer.Forget(pair); break;
            case "close": peer.Dispose(); break;
            case "device": peer.Stop(); break;
        }
        Assert.Empty(peer.Answers.Page());
        Assert.Null(await download.WaitAsync(Limit, Token));
        Assert.NotNull(chat.Store.ReadSnapshot(local.Conversation.Id));
        if (action is "stop" or "pause")
        {
            await peer.SetChatSyncAsync(pair, local.Conversation.Id, true);
            Assert.Equal(action == "pause", peer.Shared()[local.Conversation.Id] == root);
        }
        var path = Path.Combine(runtime.Paths.Root, "late.part");
        await File.WriteAllBytesAsync(path, [1, 2, 3], Token);
        var file = new SyncBlob(new string('a', 64), 3, path);
        Assert.Null(peer.Answers.Accept(pending, file));
        Assert.Null(await peer.Answers.Pull(id, "clip.mp4", AnswerTransfers.Video, 0, Token, cachedOnly: true));
    }
}
