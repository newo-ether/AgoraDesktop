using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConsumerBoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ShutdownPublishesBeforeReentryAndAggregatesFailuresInOrder()
    {
        var state = new RuntimeShutdown();
        Assert.False(state.Started());
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reentry = null;
        var first = new IOException("first");
        var last = new FormatException("last");
        int calls = 0;
        async Task<IReadOnlyCollection<Exception>> Drain()
        {
            if (Interlocked.Increment(ref calls) != 1) throw new InvalidOperationException();
            Assert.True(state.Started());
            reentry = state.Begin(Drain).AsTask();
            await finish.Task.WaitAsync(Token);
            return [first, last];
        }
        var exit = state.Begin(Drain).AsTask();
        Assert.Same(exit, reentry);
        Assert.False(exit.IsCompleted);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => Assert.Same(exit, state.Begin(Drain).AsTask()), Token)));
        finish.SetResult();
        Assert.Same(first, await Assert.ThrowsAsync<IOException>(() => exit));
        Assert.Equal([first, last], exit.Exception!.InnerExceptions);
        Assert.Same(exit, state.Begin(Drain).AsTask());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void NetworkBorrowsInjectedClientAndOwnsDefaultClient()
    {
        var settings = new DesktopSettingsStore(DesktopRuntimeTests.Paths());
        using var borrowed = new HttpClient();
        using (var network = new DesktopNetwork(settings, false, borrowed))
        {
            Assert.Same(borrowed, network.Client);
            Assert.Null(network.WebClient);
        }
        borrowed.Timeout = TimeSpan.FromSeconds(2);
        var owned = new DesktopNetwork(settings, false, null);
        Assert.NotNull(owned.WebClient);
        Assert.Same(owned.Proxy, owned.Proxy);
        owned.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owned.Client.Timeout = TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void WindowPreferencesReadLiveDisplayFlagsAndOnlyUpdateDrawerPin()
    {
        var settings = new DesktopSettingsStore(DesktopRuntimeTests.Paths());
        var window = new WindowPreferences(settings);
        Assert.Equal((true, true), window.ReadLayout());
        Assert.Equal(("", "", true), window.ReadMessageDisplay());
        settings.Update(item =>
        {
            item["thinkingSegmentDisplayMode"] = "bottom_sheet";
            item["toolCallDisplayMode"] = "timeline";
            item["reduceMotion"] = true;
            item["blurEffectsEnabled"] = false;
            item["autoExpandActiveGroup"] = "legacy";
            item["other"] = 9;
        });
        window.PinDrawer(false);
        Assert.True(window.ReducedMotion);
        Assert.Equal((false, false), window.ReadLayout());
        Assert.Equal(("bottom_sheet", "timeline", false), window.ReadMessageDisplay());
        Assert.Equal(9, settings.Read().Element.GetProperty("other").GetInt32());
    }

    [Fact]
    public async Task QueueBindingUsesCurrentMailboxAndRetiresWithPresentation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var view = new ChatPresentation(runtime, () => { }, () => { }, _ => { });
        ComposerQueueWatch? initial = null;
        using var watch = view.WatchQueue("one", owner => initial = owner);
        Assert.Same(initial, watch);
        Assert.Equal("one", watch.ConversationId);
        Assert.Null(await watch.ReadAsync()); // Empty queue has no visible delta.
        watch.Dispose();
        Assert.Null(await watch.ReadAsync());
        view.Dispose();
        Assert.Throws<ObjectDisposedException>(() => view.WatchQueue("two", _ => { }));
    }

    [Fact]
    public async Task RetiredEditorCannotAppendToReusedDraftOwnerOrReadClipboard()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IComposerEditors editors = runtime;
        var old = editors.CreateEditor("new-chat");
        old.Open();
        old.Detach();
        var current = editors.CreateEditor("new-chat");
        current.Open();
        using var bytes = new MemoryStream([1, 2, 3]);
        await old.ImportBitmapAsync("stale.png", bytes, Token);
        await old.ImportFilesAsync(["must-not-open"], images: false, Token);
        Assert.Equal(0, bytes.Position);
        Assert.True(current.Current);
        Assert.Empty(runtime.ReadComposerDraft("new-chat").Attachments);
    }

    [Fact]
    public async Task PickerTransferRejectsAReplacedDraftBeforeAppend()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var file = Path.Combine(runtime.Paths.Root, "fixture.txt");
        await File.WriteAllTextAsync(file, "attachment", Token);
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        var original = runtime.Store.ReadChatHeader("c")!;
        runtime.WriteComposerText("c", "initial");
        var editor = ((IComposerEditors)runtime).CreateEditor("c");
        editor.Open();
        IEnumerable<string> Delayed()
        {
            Assert.True(runtime.Store.DeleteConversation(original));
            SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
            runtime.WriteComposerText("c", "replacement");
            yield return file;
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            editor.ImportFilesAsync(Delayed(), images: false, Token));
        Assert.Contains("deleted during upload", failure.Message);
        Assert.False(editor.Current);
        Assert.Empty(runtime.ReadComposerDraft("c").Attachments);
        Assert.Equal("replacement", runtime.ReadComposerDraft("c").Text);
    }
}
