using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private sealed class FailingRemote : IAsyncDisposable
    {
        public Func<Task>? Reenter;
        public Task? Reentered;
        public int Attempts;
        public ValueTask DisposeAsync()
        {
            Attempts++;
            if (Attempts == 1) Reentered = Reenter!();
            throw new IOException("injected remote shutdown failure");
        }
    }

    public static async Task CheckBranchAdmissionAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-BranchTest-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var paths = new DesktopDataPaths(directory.FullName);
            await using var runtime = new DesktopRuntime(paths, client);
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [Model]);
            runtime.SetEnabledModels([new("OpenAI", Model)]);
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = "en";
                root["titleGenerationEnabled"] = false;
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = Model;
                root["desktopAutoUpdateCheck"] = false;
            });
            var seed = await runtime.Host.OpenConversation("parent").SendAsync(new DirectSendRequest(
                "parent", new JsonObjectPayload("""{"text":"Original question"}"""), Model,
                newConversation: new StoredConversation("parent", "Branch fixture", Model, 1, 1),
                conversationModelId: Model, outputMessageId: "parent-answer"),
                _ => Task.FromResult(new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted,
                    new JsonObjectPayload("""{"text":"Original answer"}"""), markUnread: false)));
            Check((await seed!.Completion.WaitAsync(Limit)).Persisted, "synthetic answer committed");
            var remote = new FailingRemote();
            var window = new MainWindow(runtime, new RecordingAlerts(), remote) { Width = 1280, Height = 800 };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                var test = new WindowTests(window, provider);
                await test.ExerciseBranchAdmissionAsync(runtime);
                await CheckVisionOwnershipAsync(window);
                var archive = Path.Combine(directory.FullName, "branch.agora");
                await runtime.ExportArchiveAsync(archive, new(true, false, false));
                var preview = window.ImportArchiveDialogAsync(archive);
                await test.UntilAsync(() => test.Lookup<Button>("CancelArchiveImport") is { IsLoaded: true }, "Archive preview available");
                test.Click("CancelArchiveImport");
                await preview.WaitAsync(Limit);
                using (var exclusive = File.Open(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Check(exclusive.Length > 0, "Cancelling the preview releases the archive");
                var confirmed = window.ImportArchiveDialogAsync(archive);
                await test.UntilAsync(() => test.Lookup<Button>("ConfirmArchiveImport") is { IsLoaded: true }, "Archive can reopen after cancellation");
                test.Click("ConfirmArchiveImport");
                remote.Reenter = window.CloseRuntimeAsync;
                var close = window.CloseRuntimeAsync();
                Check(ReferenceEquals(close, window.CloseRuntimeAsync()), "repeated exit awaits one shutdown");
                Check(!test.Find<Button>("SendButton").IsEnabled && test.Find<TextBox>("DraftInput").IsReadOnly,
                    "shutdown locks the composer while awaiting archive completion");
                await close.WaitAsync(Limit);
                await confirmed.WaitAsync(Limit);
                Check(ReferenceEquals(close, remote.Reentered), "reentrant exit waits for the confirmed archive operation");
                using (File.Open(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                bool closed = false;
                try { runtime.Host.OpenConversation("parent"); }
                catch (ObjectDisposedException) { closed = true; }
                Check(closed && remote.Attempts == 1, "runtime drains after a single failed Remote shutdown");
            }
            finally { window.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task ExerciseBranchAdmissionAsync(DesktopRuntime runtime)
    {
        var session = runtime.Host.OpenConversation("parent");
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "parent");
        WebMessageEntrance? Row(string id) => window.GetVisualDescendants().OfType<WebMessageEntrance>()
            .FirstOrDefault(r => r.Tag as string == id);
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "synthetic branch conversation listed");
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<Button>("RegenerateMessage") is { IsEffectivelyEnabled: true }, "original answer ready");
        var draft = Find<TextBox>("DraftInput");
        var old = Row("parent-answer")!;
        var before = AutomationProperties.GetAccessibilityView(old);
        var originalOffset = Find<ScrollViewer>("MessageScroll").Offset;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        session.BeforeAdmissionCommit = () =>
        {
            entered.SetResult();
            if (!release.Wait(Limit)) throw new TimeoutException();
            throw new IOException("injected pre-commit rejection");
        };
        try
        {
            Click("RegenerateMessage");
            await entered.Task.WaitAsync(Limit);
            Check(draft.IsReadOnly && !old.IsHitTestVisible && old.BranchOpacity == 0 &&
                AutomationProperties.GetAccessibilityView(old) == AccessibilityView.Raw,
                "pending admission keeps the old answer mounted and inert");
            Check(provider.Requests == 0, "no generation before commit");
        }
        finally { release.Set(); session.BeforeAdmissionCommit = null; }
        await UntilAsync(() => !draft.IsReadOnly && old.IsHitTestVisible && old.BranchOpacity == 1 &&
            Lookup<Button>("RegenerateMessage") is { IsEffectivelyEnabled: true }, "rejection restores branch commands");
        Check(ReferenceEquals(old, Row("parent-answer")) && AutomationProperties.GetAccessibilityView(old) == before &&
            Find<ScrollViewer>("MessageScroll").Offset == originalOffset && provider.Requests == 0,
            "rejection restores original answer, accessibility and scroll without sending");

        var original = Row((string)Find<Button>("EditMessage").Tag!)!;
        var edit = Find<Button>("EditMessage");
        edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<TextBox>("MessageEditText") is { IsEffectivelyVisible: true }, "edit dialog opened");
        Find<TextBox>("MessageEditText").Text = "Edited input";
        Click("SaveMessageEdit");
        await using (var response = await provider.NextAsync().WaitAsync(Limit))
            await response.FinishAsync("Immediate answer");
        await UntilAsync(() => !draft.IsReadOnly && Lookup<Button>("RegenerateMessage") is { IsEffectivelyEnabled: true } &&
            Row("parent-answer") == null, "immediate generation settled");
        var path = DesktopRuntime.SelectedMessages(runtime.Store.ReadSnapshot("parent")!);
        Check(path[0].Payload.Element.GetProperty("text").GetString() == "Edited input" &&
            ReferenceEquals(original, Row(path[0].Id)), "editing transfers the original user control to the selected branch");

        using var resume = new ManualResetEventSlim();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReply(string id, bool first, RunStatus status, bool automation)
        {
            if (id == "parent" && status == RunStatus.Completed) settled.TrySetResult();
        }
        runtime.Host.ReplyFinished += OnReply;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeAdmissionCommit = () =>
        {
            writing.SetResult();
            if (!resume.Wait(Limit)) throw new TimeoutException();
        };
        try
        {
            Click("RegenerateMessage");
            await writing.Task.WaitAsync(Limit);
            window.StartNewChat();
            draft.Text = "draft on another page";
        }
        finally { resume.Set(); session.BeforeAdmissionCommit = null; }
        await using (var response = await provider.NextAsync().WaitAsync(Limit))
            await response.FinishAsync("Background answer");
        try { await settled.Task.WaitAsync(Limit); }
        finally { runtime.Host.ReplyFinished -= OnReply; }
        Check(runtime.Store.ReadSnapshot("parent")!.Runs.All(run => !run.IsLive),
            "navigation does not stop an admitted background run");
        await UntilAsync(() => Find<Control>("Welcome").IsVisible && !draft.IsReadOnly,
            "new page stays usable through old completion");
        Check(draft.Text == "draft on another page" && provider.Requests == 2 &&
            runtime.Store.ReadSnapshot("parent")!.Runs.Count == 3, "no duplicate request or stale page mutation");
    }

    private sealed class DelayedVision : IVoiceVision
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<byte[]?> Frame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action? Ended;
        public int Disposals;
        public Task StartAsync(Window owner, bool screen, CancellationToken token) => Started.Task;
        public Task<byte[]?> SnapshotAsync(CancellationToken token) => Frame.Task;
        public void End() => Ended?.Invoke();
        public void Dispose() => Disposals++;
    }

    private static async Task CheckVisionOwnershipAsync(Window window)
    {
        var vision = new VoiceVisionSession();
        void Stop() => vision.Stop();
        var first = new DelayedVision();
        var pending = vision.StartAsync(first, window, false, default, Stop);
        first.End();
        var second = new DelayedVision();
        var next = vision.StartAsync(second, window, true, default, Stop);
        first.Started.SetResult();
        second.Started.SetResult();
        Check(!await pending.WaitAsync(Limit) && await next.WaitAsync(Limit) && first.Disposals == 1 && vision.Ready,
            "a superseded video picker and its posted Ended callback cannot replace the new source");
        var frame = vision.SnapshotAsync(default);
        vision.Stop();
        second.Frame.SetResult([1]);
        Check(await frame.WaitAsync(Limit) == null && !vision.Stop() && second.Disposals == 1,
            "an in-flight video frame is discarded after stop and the source is released once");
    }
}
