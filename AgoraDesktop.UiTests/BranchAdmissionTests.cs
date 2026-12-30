using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class BranchAdmissionTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    private sealed class FailingRemote : IAsyncDisposable
    {
        public Func<Task>? Reenter;
        public Task? Reentered;
        public int Attempts;
        public readonly IOException Failure = new("injected remote shutdown failure");
        public ValueTask DisposeAsync()
        {
            Attempts++;
            if (Attempts == 1) Reentered = Reenter!();
            throw Failure;
        }
    }

    public static async Task CheckBranchAdmissionAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        await CheckFreshMountExitAsync(desktop);
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-BranchTest-");
        var remote = new FailingRemote();
        var verified = false;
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
            runtime.RemoteServices.WatchFilo(_ => remote);
            var window = new MainWindow(runtime, new RecordingAlerts()) { Width = 1280, Height = 800 };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                var test = new BranchAdmissionTests(window, provider);
                await test.ExerciseBranchAdmissionAsync(runtime);
                await test.CompactDeletionRaceAsync(runtime);
                await CheckVisionOwnershipAsync(window);
                await VoiceLifecycleTests.CheckVoiceCaptureAsync(runtime);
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
                Check(remote.Attempts == 1 && runtime.RemoteServices.IsClosing && ReferenceEquals(close, remote.Reentered),
                    "external admission closes before pending settings, audio and archives finish");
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
            var shutdown = runtime.DisposeAsync().AsTask();
            Check(shutdown.Exception?.InnerExceptions is [var error] && ReferenceEquals(error, remote.Failure),
                "repeated disposal preserves exactly the injected remote failure");
            verified = true;
        }
        catch (IOException error) when (verified && ReferenceEquals(error, remote.Failure))
        {
            Check(remote.Attempts == 1, "disposing the fixture does not stop the remote listener twice");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckFreshMountExitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-FreshMount-");
        try
        {
            var paths = new DesktopDataPaths(directory.FullName);
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(paths, client);
            runtime.Settings.Update(root => root["desktopAutoUpdateCheck"] = false);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = paths.Database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
                    VALUES('fresh','Fresh mount',1,1,1,'{}');
                INSERT INTO runs VALUES('turn','fresh',NULL,2,0,1,2,NULL,2,0,NULL,'{}');
                WITH RECURSIVE rows(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM rows WHERE n < 11)
                INSERT INTO messages SELECT 'm'||n,'fresh',CASE WHEN n>0 THEN 'm'||(n-1) END,
                    'turn',n,NULL,CASE WHEN n=0 THEN 0 ELSE 1 END,4,n+1,NULL,'{"text":"Mount test"}' FROM rows;
                """;
            command.ExecuteNonQuery();
            var host = new MainWindow(runtime) { Width = 1280, Height = 800 };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new BranchAdmissionTests(host, provider);
                Button? Row() => host.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Name == "ConversationRow" && b.Tag is "fresh");
                await test.UntilAsync(() => Row() is { IsEffectivelyVisible: true }, "unread conversation ready");
                var column = host.FindControl<StackPanel>("MessageColumn")!;
                var closing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                int mounted = 0;
                column.Children.CollectionChanged += (_, _) =>
                {
                    if (mounted != 0) return;
                    mounted = column.Children.OfType<MessageEntrance>().Count();
                    if (mounted > 0) closing.TrySetResult(host.CloseRuntimeAsync());
                };
                Row()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await (await closing.Task.WaitAsync(Limit)).WaitAsync(Limit);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
                command.CommandText = "SELECT unread FROM conversations WHERE id='fresh'";
                Check(Convert.ToInt32(command.ExecuteScalar()) == 1 &&
                    mounted == column.Children.OfType<MessageEntrance>().Count() &&
                    test.Find<TextBox>("DraftInput").IsReadOnly && !test.Find<Button>("SendButton").IsEnabled,
                    "exit during first mount leaves the conversation unread, stops further mounting and keeps input locked");
            }
            finally { host.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task ExerciseBranchAdmissionAsync(DesktopRuntime runtime)
    {
        var session = runtime.Host.OpenConversation("parent");
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "parent");
        MessageEntrance? Row(string id) => window.GetVisualDescendants().OfType<MessageEntrance>()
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

    private async Task CompactDeletionRaceAsync(DesktopRuntime runtime)
    {
        var configuration = runtime.ReadChatModels("OpenAI:" + Model).Configuration!;
        async Task<StoredMessage> Compact(string answer, StoredMessage? replace = null)
        {
            var run = await runtime.CompactAsync("parent", configuration, retainCount: 0, expectedReplacement: replace);
            await using var response = await provider.NextAsync().WaitAsync(Limit);
            await response.FinishAsync(answer);
            Check((await run!.Completion.WaitAsync(Limit)).Persisted, "Compact answer persisted");
            return runtime.Store.ReadSnapshot("parent")!.Messages.Single(row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
        }
        async Task ConfirmDialog()
        {
            await UntilAsync(() => Lookup<Button>("CompactActions") is { IsLoaded: true, IsEffectivelyEnabled: true } &&
                !Find<ConversationCover>("ConversationCover").Active, "Compact actions available");
            Click("CompactActions");
            ClickMenuItem(await MenuAsync("Compact menu opened"), "DeleteCompactMenu");
            await UntilAsync(() => Lookup<Button>("ConfirmDelete") is { IsLoaded: true }, "Compact delete prompt opened");
        }

        var initial = await Compact("Initial summary");
        var parent = window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.Name == "ConversationRow" && button.Tag is "parent");
        parent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ConfirmDialog();
        var replacement = await Compact("Updated summary", initial);
        Check(initial.Id == replacement.Id && initial.RunId != replacement.RunId, "Recompact replaces a run under the same message ID");
        Click("ConfirmDelete");
        await UntilAsync(() => Lookup<Button>("ConfirmDelete") is { IsEnabled: true } retry &&
            AutomationProperties.GetName(retry) == "Retry", "Old Compact confirmation was rejected");
        Check(runtime.Store.ReadSnapshot("parent")!.Messages.Contains(replacement), "Old prompt leaves the replacement untouched");
        Click("CancelDeleteCompact");
        await UntilAsync(() => Lookup<Button>("ConfirmDelete") == null, "Stale Compact prompt dismissed");
        Click("CompactPill");
        await UntilAsync(() => Lookup<StackPanel>("DetailContent") is { IsLoaded: true } content &&
            content.GetVisualDescendants().OfType<MarkdownView>()
            .Any(view => !view.IsStreaming && view.Source.Contains("Updated summary")), "Replacement appears in the detail sheet");
        await CloseDetailsAsync();
        await ConfirmDialog();
        Click("ConfirmDelete");
        await UntilAsync(() => Lookup<Button>("ConfirmDelete") == null && Lookup<Button>("CompactPill") == null &&
            !Find<ConversationCover>("ConversationCover").Active, "A fresh Compact confirmation deletes the displayed row");
        Check(runtime.Store.ReadSnapshot("parent")!.Messages.All(row => row.Id != replacement.Id) &&
            provider.Requests == 4, "No deletion starts an extra generation");

        async Task<Button> OpenEditor()
        {
            await UntilAsync(() => Find<Button>("ToolsButton").IsEffectivelyEnabled, "Tools available after Compact");
            Click("ToolsButton");
            await UntilAsync(() => Lookup<Button>("ComposerCompactMenu") is { IsEffectivelyEnabled: true }, "Compact available");
            Click("ComposerCompactMenu");
            await UntilAsync(() => Lookup<Button>("StartCompact") is { IsLoaded: true }, "Compact editor open");
            return Find<Button>("StartCompact");
        }
        int saved = runtime.ReadContextOptions().RetainCount;
        var former = await OpenEditor();
        Find<TextBox>("CompactRetain").Text = "77";
        Click("CancelCompact");
        former.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<Button>("StartCompact") == null, "Cancelled Compact editor closed");
        Check(runtime.ReadContextOptions().RetainCount == saved && provider.Requests == 4,
            "A queued click during dismissal cannot save preferences or launch Compact");
        var submit = await OpenEditor();
        former.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(runtime.ReadContextOptions().RetainCount == saved, "A discarded editor cannot mutate the next visit");
        var retain = Find<TextBox>("CompactRetain");
        retain.Text = "1";
        Click("StartCompact");
        retain.Text = "99";
        submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await using (var live = await provider.NextAsync().WaitAsync(Limit))
        {
            await UntilAsync(() => Lookup<CompactPillView>("CompactPill") is { IsLoaded: true }, "Compact pill mounted");
            Click("CompactPill");
            await UntilAsync(() => Lookup<TextBlock>("CompactPending") is { IsLoaded: true }, "Pending Compact detail mounted");
            await live.FinishAsync("Accepted once");
            await UntilAsync(() => Lookup<TextBlock>("CompactPending") is { Opacity: < .01 } &&
                Lookup<CompactPillView>("CompactPill")?.Row.Status == StoredMessageStatus.Success, "Compact settled");
            await CloseDetailsAsync();
        }
        Check(runtime.ReadContextOptions().RetainCount == 1 && provider.Requests == 5,
            "Duplicate submission keeps the first confirmed settings and starts only one generation");
        var displayed = Find<CompactPillView>("CompactPill").Row;
        Click("CompactActions");
        var stale = await MenuAsync("Recompact menu captured");
        var newer = await Compact("Independent retry", displayed);
        await UntilAsync(() => Lookup<CompactPillView>("CompactPill")?.Row == newer, "New Compact run became visible");
        ClickMenuItem(stale, "RecompactMenu");
        await UntilAsync(() => !stale.IsAttachedToVisualTree(), "Stale menu retired");
        await ConfirmDialog();
        Click("CancelDeleteCompact");
        await UntilAsync(() => Lookup<Button>("ConfirmDelete") == null, "Fresh confirmation may be cancelled");
        Check(provider.Requests == 6 && runtime.Store.ReadSnapshot("parent")!.Messages.Contains(newer),
            "The old menu cannot launch a generation against the same ID's replacement");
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

        var reused = new DelayedVision();
        reused.Started.SetResult();
        Check(await vision.StartAsync(reused, window, false, default, Stop), "reusable video source initially active");
        reused.End();
        Check(await vision.StartAsync(reused, window, true, default, Stop), "same video adapter starts a new capture");
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        Check(vision.Ready && reused.Disposals == 1, "posted end from the previous capture cannot stop a reopened adapter");
        Check(vision.Stop() && reused.Disposals == 2, "each capture releases its own subscription exactly once");
    }
}
