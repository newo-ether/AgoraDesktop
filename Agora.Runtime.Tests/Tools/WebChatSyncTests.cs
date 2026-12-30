using System.Text.Json;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class WebChatSyncTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static WebBrowserView View => new("test-connection", "open", "open", 7, 0, Token);

    // Synthetic local profile. Neither a listener nor an exchange is started.
    private static PeerSyncService Pair(DesktopRuntime runtime)
    {
        var directory = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "test-sync"));
        var profile = new PeerProfile("127.0.0.1", [], [], [], [], [], [1, 2, 3],
            Wire.Pack(new object[] { new byte[32], new byte[32], new byte[32] }));
        File.WriteAllBytes(Path.Combine(directory.FullName, "device.v1"), runtime.LocalProtection.Protect(
            "peer/device.v1", JsonSerializer.SerializeToUtf8Bytes(profile), true));
        return runtime.BrowserSync = new PeerSyncService(runtime.Store, directory.FullName, runtime);
    }

    private static void Seed(DesktopRuntime runtime, string id, string payload = "{}")
    {
        string run = "run-" + id, user = "user-" + id, answer = "answer-" + id;
        var identity = new RunEffectIdentity(id, 1, run, 0, "input");
        runtime.Store.AdmitGraph(identity, new StoredRun(run, id, null, RunStatus.Active, 0, 1, 1),
            [new(user, id, null, run, 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
                consumedAtPass: 0, payload: new("""{"text":"Hello","images":[],"attachmentMeta":"{}"}""")),
             new(answer, id, user, run, 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 1,
                "model", payload: new("""{"text":""}"""))],
            [new(null, user), new(user, answer)], "model", 1, true, new(id, "Fixture", "model", 1, 1, payload: new(payload)), null);
        Assert.True(runtime.Store.FinishRun(identity, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint(answer, StoredMessageStatus.Success, new("""{"text":"Reply"}"""))], 2, false));
    }

    private static JsonElement Command(WebBrowserView view, string value, string? requestId = null,
        string conversationId = "drawer", long actionId = 1) => JsonSerializer.SerializeToElement(new
        { type = "conversation_sync", connectionId = view.Id, seq = view.Sequence, actionId, conversationId, value, requestId });

    private static async Task<JsonElement> Request(WebChatSync handler, string action, string? offer = null,
        string id = "drawer", WebBrowserView? scope = null)
    {
        var view = scope ?? View;
        return JsonSerializer.SerializeToElement(await handler.ExecuteAsync(view, Command(view, action, offer, id)));
    }

    private static string Offer(JsonElement reply) => reply.GetProperty("requestId").GetString()!;

    [Fact]
    public async Task SocketInspectsAnotherChatThenStopsWithoutDeletingItsHistory()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime, "open");
        Seed(runtime, "drawer");
        await using var peer = Pair(runtime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new WebUiSearchTests.Socket();
        var session = new WebBrowserSession(runtime, socket, "browser");
        var view = View with { Id = session.Id };
        var serving = session.ServeAsync(timeout.Token);
        async Task<JsonElement> Send(string action, int index, string? requestId = null)
        {
            socket.Send(Command(view, action, requestId, actionId: index));
            var response = await socket.Until("conversation_sync", timeout.Token);
            Assert.Equal(view.Id, response.GetProperty("connectionId").GetString());
            Assert.Equal(view.Sequence, response.GetProperty("seq").GetInt64());
            Assert.Equal(index, response.GetProperty("actionId").GetInt32());
            Assert.Equal("drawer", response.GetProperty("conversationId").GetString());
            Assert.DoesNotContain(runtime.Store.NewChatSync.Pair!, response.ToString());
            Assert.DoesNotContain(runtime.Paths.Root, response.ToString());
            return response;
        }
        try
        {
            socket.Send(new { type = "open", seq = view.Sequence, conversationId = view.ConversationId });
            await socket.Until("opened", timeout.Token);
            var inspected = await Send("inspect", 1);
            Assert.True(inspected.GetProperty("available").GetBoolean());
            Assert.Empty(peer.Shared());
            var started = await Send("start", 2, Offer(inspected));
            Assert.True(started.GetProperty("success").GetBoolean());
            Assert.True(started.GetProperty("shared").GetBoolean());
            Assert.Equal("drawer", Assert.Single(peer.Shared()).Key);
            Assert.NotEqual(Offer(inspected), Offer(started));
            var stopped = await Send("stop", 3, Offer(started));
            Assert.True(stopped.GetProperty("success").GetBoolean());
            Assert.False(stopped.GetProperty("shared").GetBoolean());
            Assert.Empty(peer.Shared());
            Assert.Equal(2, runtime.Store.ReadSnapshot("drawer")!.Messages.Count);
            Assert.False((await Send("start", 4, Offer(started))).GetProperty("success").GetBoolean());
            Assert.Empty(peer.Shared());
        }
        finally
        {
            socket.End();
            await serving;
        }
    }

    [Fact]
    public async Task RejectsStaleOffersReconnectsRetargetingAndCancelledAdmissions()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime, "drawer");
        Seed(runtime, "open");
        var handler = new WebChatSync(runtime.Store, runtime.IsChat, () => runtime.RemoteServices.IsClosing ? null : runtime.BrowserSync);
        Assert.False((await Request(handler, "inspect")).GetProperty("available").GetBoolean());
        await using var peer = Pair(runtime);
        async Task<string> Inspect() => Offer(await Request(handler, "inspect"));
        async Task Reject(WebChatSync endpoint, string key, string id = "drawer", WebBrowserView? view = null)
        {
            var reply = await Request(endpoint, "start", key, id, view);
            Assert.False(reply.GetProperty("success").GetBoolean());
            Assert.Empty(Offer(reply));
            Assert.Empty(peer.Shared());
        }

        var original = await Inspect();
        await Inspect();
        await Reject(handler, original);
        await Reject(handler, await Inspect(), "open");
        await Reject(new WebChatSync(runtime.Store, runtime.IsChat, () => runtime.RemoteServices.IsClosing ? null : runtime.BrowserSync), await Inspect(), view: View with { Id = "reconnect" });
        await Reject(handler, await Inspect(), view: View with { Sequence = 8 });
        await Reject(handler, await Inspect(), view: View with { ConversationId = null, Target = "new" });
        var oldGrant = await Inspect();
        await peer.ShareAsync("drawer");
        await peer.UnshareAsync("drawer");
        await Reject(handler, oldGrant);
        var priorPolicy = await Inspect();
        await peer.SetSyncNewChatsAsync(true);
        await Reject(handler, priorPolicy);
        var current = await Inspect();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Request(handler, "start", current, scope: View with { Token = stop.Token }));
        Assert.Empty(peer.Shared());
        Assert.Null(await handler.ExecuteAsync(View, Command(View with { Id = "other" }, "start", current)));
        Assert.Null(await handler.ExecuteAsync(View, Command(View with { Sequence = 5 }, "start", current)));
        Assert.Null(await handler.ExecuteAsync(View, Command(View, "start", current, actionId: 0)));
        Assert.Empty(peer.Shared());
    }

    [Fact]
    public async Task DisconnectWhileWaitingForPeerAdmissionInvalidatesAnInspectedChat()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime, "drawer");
        await using var peer = Pair(runtime);
        bool connected = true;
        var handler = new WebChatSync(runtime.Store, runtime.IsChat, () => connected ? peer : null);
        var inspected = await Request(handler, "inspect");
        Assert.True(inspected.GetProperty("available").GetBoolean());
        connected = false;
        var denied = await Request(handler, "start", Offer(inspected));
        Assert.False(denied.GetProperty("success").GetBoolean());
        Assert.Empty(peer.Shared());
    }

    [Fact]
    public async Task PeerChecksConnectionAtGrantAdmissionAndRejectsForeignBindings()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime, "drawer");
        await using var peer = Pair(runtime);
        var choice = peer.ChatChoice("drawer");
        var pair = runtime.Store.NewChatSync.Pair!;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            peer.ChangeChatAsync(pair, choice, start: true, () =>
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }));
        Assert.Empty(peer.Shared());
        var handler = new WebChatSync(runtime.Store, runtime.IsChat, () => runtime.RemoteServices.IsClosing ? null : runtime.BrowserSync);
        var offer = Offer(await Request(handler, "inspect"));
        runtime.Store.ShareSync(new string('a', 64), "drawer");
        var rejected = await Request(handler, "start", offer);
        Assert.False(rejected.GetProperty("success").GetBoolean());
        Assert.False((await Request(handler, "inspect")).GetProperty("available").GetBoolean());
        Assert.Empty(peer.Shared());
    }

    [Fact]
    public async Task RejectsIneligibleTargetsAndRetryWhilePausedButAllowsRevocation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime, "drawer");
        Seed(runtime, "task", """{"taskId":"automation"}""");
        Seed(runtime, "child", """{"origin":"subagent","parentConversationId":"drawer"}""");
        Seed(runtime, "orphan", """{"origin":"subagent"}""");
        Seed(runtime, "legacy-child", """{"parentConversationId":"drawer"}""");
        await using var peer = Pair(runtime);
        var handler = new WebChatSync(runtime.Store, runtime.IsChat, () => runtime.RemoteServices.IsClosing ? null : runtime.BrowserSync);
        foreach (var id in new[] { "missing", "task", "child", "orphan", "legacy-child" })
        {
            var unavailable = await Request(handler, "inspect", id: id);
            Assert.True(unavailable.GetProperty("success").GetBoolean());
            Assert.False(unavailable.GetProperty("available").GetBoolean());
            Assert.Empty(Offer(unavailable));
        }
        await peer.ShareAsync("drawer");
        await peer.SetChatSyncAsync(runtime.Store.NewChatSync.Pair!, "drawer", false);
        var paused = await Request(handler, "inspect");
        Assert.True(paused.GetProperty("shared").GetBoolean());
        Assert.True(paused.GetProperty("paused").GetBoolean());
        Assert.False(paused.GetProperty("canRetry").GetBoolean());
        Assert.False((await Request(handler, "retry", Offer(paused))).GetProperty("success").GetBoolean());
        var resumed = await Request(handler, "start", Offer(await Request(handler, "inspect")));
        Assert.True(resumed.GetProperty("success").GetBoolean());
        Assert.True(peer.ChatChoice("drawer").Enabled);
        peer.Stop();
        Assert.False((await Request(handler, "stop", Offer(resumed))).GetProperty("success").GetBoolean());
        var stopped = await Request(handler, "stop", Offer(await Request(handler, "inspect")));
        Assert.True(stopped.GetProperty("success").GetBoolean());
        Assert.Empty(peer.Shared());
    }
}
