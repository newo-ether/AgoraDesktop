using System.Security.Cryptography;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class PeerListTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    public static async Task RunPeerListAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        if (width == 1280)
            await RunPeerWindowAsync(desktop, width, (test, runtime) => test.ToggleExistingChatAsync(runtime));
        await RunPeerWindowAsync(desktop, width, (test, runtime) => test.ForgetPeerOnExitAsync(width == 480, runtime));
        await RunPeerWindowAsync(desktop, width, (test, runtime) => test.VerifyPeerListAsync(width == 480, runtime));
    }

    private static async Task RunPeerWindowAsync(IClassicDesktopStyleApplicationLifetime desktop, int width,
        Func<PeerListTests, DesktopRuntime, Task> verify)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-PeerUiTest-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var paths = new DesktopDataPaths(directory.FullName);
            await using var runtime = new DesktopRuntime(paths, client);
            bool narrow = width == 480;
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = narrow ? "zh" : "en";
                root["themeMode"] = narrow ? "DARK" : "LIGHT";
                root["desktopAutoUpdateCheck"] = false;
            });
            SeedPausedPeer(paths);
            var window = new MainWindow(runtime) { Width = width, MinWidth = width, Height = narrow ? 720 : 800 };
            desktop.MainWindow = window;
            window.Show();
            try { await verify(new PeerListTests(window, provider), runtime); }
            finally
            {
                // A timed-out assertion must not turn cleanup into a second
                // failure by deleting a grant file whose writer is still open.
                try { await window.CloseRuntimeAsync(); }
                finally { window.Close(); }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task ToggleExistingChatAsync(DesktopRuntime runtime)
    {
        const string id = "test-0";
        Button? Row() => window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Name == "ConversationRow" && b.Tag is id);
        await UntilAsync(() => Row() is { IsEffectivelyVisible: true } && runtime.BrowserSync != null,
            "Paired conversation available");
        Row()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<Border>("UserBubble")?.Tag is "question" &&
            !Find<ConversationCover>("ConversationCover").Active, "Existing conversation ready for menu actions");
        Click("MoreButton");
        var menu = await MenuAsync("Existing chat menu opened");
        var toggle = (ToggleButton)menu.Items.Single(button => button.Name == "ConversationSync");
        var peer = runtime.BrowserSync!;
        ClickMenuItem(menu, "ConversationSync");
        await UntilAsync(() => toggle.IsChecked == true && peer.Shared().ContainsKey(id), "Share on first click");
        string root = peer.Shared()[id];
        foreach (bool enabled in new[] { false, true, false, true })
        {
            ClickMenuItem(menu, "ConversationSync");
            await UntilAsync(() => toggle.IsChecked == enabled && peer.Details(id)?.ChatEnabled == enabled,
                "Same open menu changes Sync Chat to " + enabled);
            Check(toggle.IsAttachedToVisualTree() && peer.Shared()[id] == root, "Switch retains the original grant");
        }
        await peer.UnshareAsync(id);
        ClickMenuItem(menu, "ConversationSync");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        await UntilAsync(() => toggle.IsChecked == false, "Menu reflects the retired grant");
        Check(!peer.Shared().ContainsKey(id), "An obsolete menu action cannot grant a stopped chat again");
        ClickMenuItem(menu, "ConversationSync");
        await UntilAsync(() => toggle.IsChecked == true && peer.Shared().TryGetValue(id, out var next) && next != root,
            "An explicit new share creates a fresh grant");
    }

    private async Task ForgetPeerOnExitAsync(bool narrow, DesktopRuntime runtime)
    {
        var path = Path.Combine(runtime.Paths.Root, "peer-sync", "device.v1");
        await UntilAsync(() => runtime.BrowserSync?.Paired == true, "Test device is paired");
        Click("SettingsButton");
        var nav = narrow ? "SettingsHomesync" : "SettingsNavsync";
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "Device Sync navigation");
        Click(nav);
        await UntilAsync(() => Lookup<Button>("PeerOptions") is { IsLoaded: true }, "Paired device menu available");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        foreach (bool useMenu in new[] { false, true })
        {
            Check(Lookup<TextBox>("PeerAddress") == null && Lookup<Border>("RouteNetwork") == null,
                "No connection controls on the paired overview");
            if (useMenu)
            {
                Click("PeerOptions");
                ClickMenuItem(await MenuAsync("Device actions"), "PeerEdit");
            }
            else Click("PeerEnabled");
            await UntilAsync(() => Lookup<TextBox>("PeerAddress") is { IsLoaded: true } && Lookup<Button>("PeerOptions") == null &&
                Lookup<Button>("SettingsBack") is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }, "Edit opens connection fields");
            Check(Lookup<Border>("RouteNetwork") != null && Lookup<Button>("PeerPaused") != null &&
                runtime.BrowserSync?.Enabled == false, "Editing shows tips without resuming the device");
            Click("SettingsBack");
            await UntilAsync(() => Lookup<Button>("PeerOptions") is { IsLoaded: true } && Lookup<TextBox>("PeerAddress") == null,
                "Back returns to Device Sync");
        }
        Click("PeerOptions");
        ClickMenuItem(await MenuAsync("Device actions for disconnect"), "PeerForget");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Forget requires confirmation");
        var pending = window.PendingPeerSettingsActions;
        Check(!pending.IsCompleted, "Forget is tracked until the decision and write settle");
        if (!narrow) Click("ConfirmShellDialog");
        await window.CloseRuntimeAsync().WaitAsync(Limit);
        Check(pending.IsCompletedSuccessfully && File.Exists(path) == narrow && runtime.BrowserSync == null,
            narrow ? "Exit keeps a pairing with an unanswered prompt" : "Exit persists a confirmed forget before closing sync");
    }

    // No listener, model requests or real key material. Seed this test's new, private database only.
    private static void SeedPausedPeer(DesktopDataPaths paths)
    {
        byte[] roster = [1, 2, 3];
        // CBOR array of three synthetic public key descriptors.
        byte[] phoneKeys = [0x83, 0x58, 32, .. new byte[32], 0x58, 32, .. new byte[32], 0x58, 32, .. new byte[32]];
        var profile = new { Address = "127.0.0.1", Roster = roster, PhoneKeys = phoneKeys, Enabled = false };
        var data = ExecutionPlatform.Current.Protection(false).Protect("peer/device.v1", JsonSerializer.SerializeToUtf8Bytes(profile), true);
        var folder = Directory.CreateDirectory(Path.Combine(paths.Root, "peer-sync"));
        File.WriteAllBytes(Path.Combine(folder.FullName, "device.v1"), data);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE ids(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM ids WHERE i<240)
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
            SELECT 'test-'||i,(CASE WHEN i%2=0 THEN 'Result ' ELSE 'Other ' END)||i,241-i,241-i,0,'{}' FROM ids;
            INSERT INTO runs VALUES('turn','test-0',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('question','test-0',NULL,'turn',0,NULL,0,4,1,NULL,'{"text":"Example"}');
            INSERT INTO sync_roots(root,pair,conversation_id) VALUES($root,$pair,'test-240');
            INSERT INTO sync_full(root) VALUES($root);
            """;
        command.Parameters.AddWithValue("$pair", Convert.ToHexStringLower(SHA256.HashData(roster)));
        command.Parameters.AddWithValue("$root", new string('a', 64));
        command.ExecuteNonQuery();
    }

    private static void VerifyDrawerStatusLayout()
    {
        var row = new ConversationRow("layout", () => { }, _ => { }, true);
        row.Measure(new Size(300, 44));
        row.Arrange(new Rect(0, 0, 300, 44));
        Check(row.More.Bounds == new Rect(264, 6, 32, 32) && row.More.CornerRadius == new CornerRadius(16),
            "Drawer options ripple is inset 4px from the capsule top, bottom and end");
        Check(row.More.Content is MaterialIcon { Width: 20, Height: 20 }, "Drawer options keeps the 20px WebUI glyph");
        var body = (Grid)row.Row.Content!;
        var icon = body.GetVisualDescendants().OfType<MaterialIcon>().Single(t => t.Name == "ConversationSyncStatus");
        foreach (var (status, generating, unread, interaction, used) in new[]
        {
            ("Syncing", true, false, (string?)null, 50), ("Synced", false, true, null, 50),
            ("Paused", false, false, "Question", 50), ("Sync blocked", false, false, null, 24),
            ("Synced", false, false, null, 24), ("", false, false, null, 0)
        })
        {
            row.Update(new string('A', 120), false, generating, unread, interaction);
            row.SetPeerStatus(status);
            ((StackPanel)body.Children[1]).InvalidateMeasure();
            body.InvalidateMeasure();
            body.Measure(new Size(300, 40));
            body.Arrange(new Rect(0, 0, 300, 40));
            Check(Math.Abs(row.Title.Bounds.Width - (300 - used)) < .1, $"Title adapts to {used}px of visible icons");
            if (!icon.IsVisible) continue;
            double start = icon.TranslatePoint(default, body)!.Value.X;
            Check(Math.Abs(start + icon.Bounds.Width - 300) < .1, "Sync icon is right aligned");
            if (!row.Indicator.IsVisible) continue;
            var glyph = row.Indicator.Child!;
            double end = row.Indicator.TranslatePoint(new Point(18, 0), body)!.Value.X;
            Check(Math.Abs(start - end - 8) < .1, "Activity and sync icons keep their gap");
            var center = glyph.TranslatePoint(new Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2), body)!.Value;
            Check(Math.Abs(center.X - 267) < .1 && Math.Abs(center.Y - 20) < .1, "Activity indicators share the same center");
        }
    }

    private async Task VerifyPeerListAsync(bool narrow, DesktopRuntime runtime)
    {
        VerifyDrawerStatusLayout();
        var legend = new ContextUsageMenu(new ContextUsage(4096, 10, 20, 30, 80, true), true).Legend;
        var labels = legend.Children.Cast<Grid>().Select(row => ((TextBlock)row.Children[1]).Text);
        Check(labels.SequenceEqual(narrow ? new[] { "系统提示", "工具", "消息", "空闲", "预留" }
            : new[] { "System prompt", "Tools", "Messages", "Free", "Reserved" }), "Context legend uses the active language");
        Find<Button>("SettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var nav = narrow ? "SettingsHomesync" : "SettingsNavsync";
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "Device Sync navigation");
        Click(nav);
        await UntilAsync(() => Lookup<Button>("PeerShare0") is { IsLoaded: true }, "Sync list available");
        CheckChatIcon("PeerShare0");
        var list = Find<DrawerList>("PeerChatList");
        var group = (StackPanel)list.Parent!;
        Check(group.Children.Count == 3 && group.Children[1] is Border search &&
            search.CornerRadius.BottomLeft == 5 && list.Bounds.Top - search.Bounds.Bottom == 2 &&
            Find<Button>("PeerShare0").CornerRadius.TopLeft == 5, "Search and chats form one group");
        var viewport = list.GetVisualAncestors().OfType<ScrollViewer>().First();
        Check(list.Children.Count < 40, "Only rows near the viewport are mounted");
        Check(Find<TextBlock>("PeerLocalDescription").Text!.Contains("127.0.0.1") &&
            Find<Button>("PeerEnabled").GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text?.StartsWith("Android · ") == true), "Devices identify the local PC and paired phone");
        Check(Find<Border>("Welcome").Child == Find<TextBlock>("WelcomeText"), "New Chat contains only the greeting");
        await new LibraryReviewTests(window, provider).VerifyLibraryReviewAsync(narrow);
        var library = Find<Button>("LibraryRow2");
        double libraryHeight = library.Bounds.Height;
        Click("LibraryRow2");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Library row opens consent");
        var grants = runtime.InstructionGrants!;
        string pair = runtime.Store.NewChatSync.Pair!;
        var consent = window.PendingPeerSettingsActions;
        Check(!consent.IsCompleted, "Grant action remains pending until a decision and its storage write");
        Click("ConfirmShellDialog");
        await consent.WaitAsync(Limit);
        Check(grants.Controls(pair)[1] is [byte[] { Length: 32 }, null], "Local consent is durable without counterpart approval");
        await UntilAsync(() => Lookup<ToggleButton>("Library2")?.IsChecked == true &&
            Lookup<TextBlock>("LibraryRow2Description")?.Text == (narrow ? "等待另一台设备确认" : "Waiting for the other device"),
            "Library row reports pending consent inline");
        Check(ReferenceEquals(library, Find<Button>("LibraryRow2")) && library.Bounds.Height == libraryHeight &&
            !Find<Button>("ReviewLibrary2").IsVisible, "No second review row or layout shift on consent");
        // Counterpart consent is synthetic. Only this window's temporary store is touched.
        var controls = grants.Controls(pair);
        object?[][] counterpart = [[], [RandomNumberGenerator.GetBytes(32), controls[1][0]], [], []];
        grants.Agree(pair, 0, controls, counterpart);
        var journal = grants.Agree(pair, 0, grants.Controls(pair), counterpart).Single();
        runtime.Skills.Create("guide.md", "One paragraph");
        journal.Scan();
        runtime.Skills.Delete("guide.md");
        journal.Scan();
        await UntilAsync(() => Find<Button>("ReviewLibrary2").IsEffectivelyVisible, "Pending change shows Review");
        var reviewButton = Find<Button>("ReviewLibrary2");
        reviewButton.BringIntoView();
        await UntilAsync(() => reviewButton.Bounds.Height >= 40, "Review action measured");
        var action = (StackPanel)reviewButton.Content!;
        var summary = Find<TextBlock>("LibraryRow2Description");
        var buttonOrigin = reviewButton.TranslatePoint(default, library)!.Value;
        var summaryOrigin = summary.TranslatePoint(default, library)!.Value;
        Check(((TextBlock)action.Children[0]).Text == (narrow ? "处理" : "Review") &&
            action.Children[1] is MaterialIcon { Width: 18, Height: 18 } && action.Spacing == 8,
            "Tonal Review action has a localized label and forward icon");
        Check(Math.Abs(buttonOrigin.X - summaryOrigin.X) < 1 && buttonOrigin.Y >= summaryOrigin.Y + summary.Bounds.Height &&
            reviewButton.Background == window.Resources["Selection"] && reviewButton.Foreground == window.Resources["OnSelection"],
            "Review follows the supporting text with the secondary container palette");
        await Snapshot("library-review-button");
        Click("ReviewLibrary2");
        await UntilAsync(() => Lookup<TextBlock>("PageDialogTitle")?.Text == "guide.md", "Review opens the pending item");
        Check(Lookup<Button>("ConfirmShellDialog") == null && Find<ToggleButton>("Library2").IsChecked == true,
            "Review leaves sharing enabled");
        await Snapshot("library-removed");
        Click("ApplyLibrary");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        await UntilAsync(() => !Find<Button>("ReviewLibrary2").IsVisible &&
            Find<ToggleButton>("Library2").IsChecked == true, "Review disappears after keeping the copy");
        Check(runtime.Skills.Read("guide.md") == "One paragraph", "Keep restores the removed copy");
        Click("Library2");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Independent library switch opens stop");
        Click("ConfirmShellDialog");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        Check(grants.Controls(pair)[1].Length == 0, "Stopping removes the persisted grant");
        await UntilAsync(() => Find<ToggleButton>("Library2").IsChecked == false &&
            Find<TextBlock>("LibraryRow2Description").Text == (narrow ? "仅限本机" : "This device only"),
            "Stopping library sync restores the same row");
        Check(Find<ToggleButton>("PeerSyncNewChats").IsChecked == false, "Sync New Chats starts off on an existing device");
        var peer = runtime.BrowserSync!;
        await peer.SetSyncNewChatsAsync(true);
        Click("PeerSyncNewChats");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        Check(peer.SyncNewChats && Find<ToggleButton>("PeerSyncNewChats").IsChecked == true,
            "A stale preference switch never reverses the newer saved choice");
        Click("PeerSyncNewChats");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        Check(!peer.SyncNewChats, "An explicit click after refresh can disable the preference");
        Click("PeerSyncNewChats");
        await UntilAsync(() => Find<ToggleButton>("PeerSyncNewChats").IsChecked == true, "Sync New Chats accepts a local preference while paused");
        Check(Find<ToggleButton>("PeerShare0").IsChecked == false, "Enabling the preference never shares older chats");
        Click("PeerShare0");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        await UntilAsync(() => Lookup<TextBlock>("PeerShare0Description")?.Text?.Contains(
            narrow ? "设备同步已暂停" : "Device sync paused") == true, "One click enables full sharing without a dialog");
        await Snapshot("device-sync");
        Click("PeerShare0Details");
        await UntilAsync(() => Lookup<Button>("ClosePeerDetails") is { IsLoaded: true }, "Open per-chat sync details");
        await Snapshot("sync-details");
        Check(Find<TextBlock>("PageDialogTitle").Text == "Result 0" &&
            Find<TextBlock>("PeerDelivery").Text == (narrow ? "设备同步已暂停" : "Device sync paused") &&
            !Find<Button>("RetryPeerChat").IsVisible, "Paused chat uses its own title and has no retry action");
        Check(Find<Border>("SheetHandle").IsVisible && Find<Border>("PeerSummaryCard").Margin.Left == 24,
            "Device and delivery use the shared bottom sheet layout");
        Click("ClosePeerDetails");
        await UntilAsync(() => Lookup<Button>("ClosePeerDetails") == null, "Close sync details");
        Check(Find<ToggleButton>("PeerShare0").IsChecked == true, "Details leave sharing unchanged");
        Click("PeerSharedOnly");
        await UntilAsync(() => list.TotalHeight == 2 * 74, "Only shared chats including paused devices");
        Check(Find<Button>("PeerShare1").Tag as string == "test-240", "Shared filter preserves conversation identity");
        Click("PeerSharedOnly");
        await UntilAsync(() => list.TotalHeight == 241 * 74, "All conversations restored without changing scope");
        await ReachEnd(240);
        viewport.ScrollToHome();
        await UntilAsync(() => Lookup<Button>("PeerShare0") != null, "First row remounted");
        var filter = Find<TextBox>("PeerFilter");
        filter.Text = "no matches";
        await UntilAsync(() => Lookup<Button>("PeerEmpty") is { IsLoaded: true }, "Empty chat search result");
        CheckChatIcon("PeerEmpty");
        filter.Text = "result";
        await UntilAsync(() => list.TotalHeight == 121 * 74 && list.Bounds.Height == list.TotalHeight, "All matching chats indexed");
        await ReachEnd(120);
        var before = viewport.Offset;
        Click("PeerShare120");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        await UntilAsync(() => Lookup<ToggleButton>("PeerShare120") is { IsChecked: false, IsEffectivelyEnabled: true } &&
            Lookup<Button>("PeerShare120Details") != null, "Switch pauses and keeps details");
        Click("PeerShare120");
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        await UntilAsync(() => Lookup<ToggleButton>("PeerShare120") is { IsChecked: true, IsEffectivelyEnabled: true } &&
            Lookup<TextBlock>("PeerShare120Description")?.Text == (narrow ? "设备同步已暂停" : "Device sync paused"),
            "Switch resumes while the device stays paused");
        Check(before == viewport.Offset && filter.Text == "result", "Status change preserves scroll and query");
        viewport.ScrollToHome();
        await UntilAsync(() => Lookup<Button>("PeerShare0Details") is { IsLoaded: true }, "Return to shared chat");
        Click("PeerShare0Details");
        await UntilAsync(() => Lookup<Button>("PeerActionTrash") is { IsLoaded: true }, "Shared actions available");
        Check(Find<Button>("PeerActionCopy").IsVisible && Find<Button>("PeerActionPause").IsVisible,
            "Pause and local copy are separate from deletion");
        Click("PeerActionTrash");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Trash requires confirmation");
        Check(!window.PendingPeerSettingsActions.IsCompleted, "Trash confirmation participates in exit drain");
        Check(Find<Control>("PageDialogLayer").GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text?.Contains("Android · ") == true && t.Text.Contains(Environment.MachineName)),
            "Deletion identifies both devices");
        Click("ConfirmShellDialog");
        await UntilAsync(() => Lookup<Button>("PeerManagedtest-0") is { IsLoaded: true }, "Shared Trash retains the chat");
        Click("PeerManagedtest-0");
        await UntilAsync(() => Lookup<Button>("PeerActionRestore") is { IsLoaded: true }, "Restore creates a new identity");
        Click("PeerActionPurge");
        await UntilAsync(() => Lookup<Button>("CancelShellDialog") is { IsLoaded: true }, "Purge requires separate confirmation");
        Click("CancelShellDialog");
        await UntilAsync(() => Lookup<Button>("CancelShellDialog") == null, "Purge cancelled");
        Check(Find<Button>("PeerManagedtest-0").IsVisible, "Cancelled purge leaves the chat recoverable");
        Click("PeerEmptyTrash");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Confirm clearing both devices");
        var empty = window.PendingPeerSettingsActions;
        Check(!empty.IsCompleted, "Empty Trash participates in exit drain");
        Click("ConfirmShellDialog");
        await empty.WaitAsync(Limit);
        await UntilAsync(() => Lookup<Button>("PeerEmptyTrash") == null && Lookup<Button>("PeerManagedtest-0") == null,
            "Empty trash removes its section without a deleted placeholder while offline");
        Check(provider.Requests == 0, "Sync list made no model requests");
        await new WebUiPasswordTests(window, provider).WebUiPasswordAsync(narrow);
        var detachedPassword = Find<Button>("WebUiPassword");
        var detachedHttps = Find<Button>("WebUiHttps");
        var https = runtime.RemoteServices.WebUi.Https;
        library.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await window.PendingPeerSettingsActions.WaitAsync(Limit);
        Check(Lookup<Button>("ConfirmShellDialog") == null && grants.Controls(pair)[1].Length == 0,
            "Old library row cannot reopen consent after leaving sync");
        filter.Text = "detached filter";
        await UntilAsync(() => !Find<DesktopSettingsNavigation>("SettingsNavigation").IsTransitioning, "WebUI page settled");
        if (narrow) Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "Return to device sync navigation");
        Click(nav);
        await UntilAsync(() => Lookup<TextBox>("PeerFilter") is { IsLoaded: true }, "Reopened sync filter");
        Check(string.IsNullOrEmpty(Find<TextBox>("PeerFilter").Text), "Detached search cannot change the reopened sync page");
        await UntilAsync(() => Lookup<Button>("PeerShare0") is { IsLoaded: true }, "Reopened sync catalog populated");
        await UntilAsync(() => !detachedPassword.IsLoaded && !detachedHttps.IsLoaded, "Old WebUI controls unloaded");
        detachedPassword.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        detachedHttps.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Lookup<MaterialPageDialog>("PageDialogLayer") == null && runtime.RemoteServices.WebUi.Https == https,
            "Unloaded WebUI controls cannot open dialogs or change HTTPS from sync");
        Click("LibraryRow2");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Consent pending at shutdown");
        if (!narrow) Click("ConfirmShellDialog");
        await window.CloseRuntimeAsync().WaitAsync(Limit);
        Check(window.PendingPeerSettingsActions.IsCompletedSuccessfully &&
            (narrow ? grants.Controls(pair)[1].Length == 0 : grants.Controls(pair)[1] is [byte[] { Length: 32 }, null]),
            narrow ? "Exit leaves an unanswered request unapproved" : "Exit persists the confirmed grant before shutdown");

        void CheckChatIcon(string name)
        {
            var row = Find<Button>(name);
            var leading = row.GetVisualDescendants().OfType<MaterialIcon>().First();
            Check(leading.Foreground is not null && Equals(leading.Foreground, row.FindResource("Muted")),
                "Sync chat outline uses the Remote secondary foreground on " + name);
        }

        async Task ReachEnd(int index)
        {
            viewport.ScrollToEnd();
            await UntilAsync(() => Lookup<Button>("PeerShare" + index)?.Tag as string == "test-240",
                "Last chat reachable");
            await UntilAsync(() => Lookup<TextBlock>($"PeerShare{index}Description")?.Text?.Contains(
                narrow ? "设备同步已暂停" : "Device sync paused") == true, "Last chat shows paused status");
        }
    }
}
