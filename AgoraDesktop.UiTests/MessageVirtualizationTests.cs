using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class MessageVirtualizationTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    // A pagination window containing one user turn still needs bounded visuals.
    public static async Task CheckMessageVirtualizationAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        await CheckHistoryWindowAsync(desktop, 1280);
        await CheckHistoryWindowAsync(desktop, 480);
    }

    private static async Task CheckHistoryWindowAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-WindowTest-");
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
                root["themeMode"] = width == 480 ? "DARK" : "LIGHT";
                root["titleGenerationEnabled"] = false;
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = Model;
                root["desktopAutoUpdateCheck"] = false;
            });
            SeedLongTurn(paths);
            var window = new MainWindow(runtime) { Width = width, MinWidth = 480, Height = 800 };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                var tests = new MessageVirtualizationTests(window, provider);
                if (width == 1280)
                {
                    await new MessageMountTests(window, provider).CheckMessageMountAsync();
                    await new ThreadSearchTests(window, provider).CheckThreadSearchAsync(runtime);
                }
                await new AgentSwitchTests(window, provider).CheckAgentSwitchesAsync(width == 480);
                if (width == 1280) await new ThreadSearchTests(window, provider).SearchBeforeSwitchAsync();
                else tests.Click("DrawerToggle");
                await tests.CheckHistoryPagesAsync();
                Check(provider.Requests == 0, "paging never starts requests");
                if (width == 1280)
                {
                    await tests.CheckLongTurnAsync();
                    Check(provider.Requests == 1, "Only explicit regeneration started a request");
                    window.Width = width;
                }
                await tests.NewChatAsync();
                await new ComposerQueueTests(window, provider).CheckQueueMotionAsync();
                await tests.NewChatAsync();
                await tests.CheckLivePlanAsync();
                await tests.DeleteFamilyAsync(runtime, width == 480);
            }
            finally { window.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void SeedLongTurn(DesktopDataPaths paths)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
            VALUES('long','Long turn',2,2,0,'{}'),
                ('parent','Agent family',3,3,0,'{"todoJson":"[{\"content\":\"Parent\"}]"}'),
                ('child','Review',4,4,0,'{"origin":"subagent","parentConversationId":"parent","todoJson":"[{\"content\":\"Child\",\"status\":\"completed\"}]"}');
            INSERT INTO runs VALUES('p','parent',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO runs VALUES('c','child',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('parent-user','parent',NULL,'p',0,NULL,0,4,1,NULL,'{"text":"Parent question"}');
            INSERT INTO messages VALUES('child-user','child',NULL,'c',0,NULL,0,4,1,NULL,'{"text":"Child task"}');
            INSERT INTO messages VALUES('child-answer','child','child-user','c',1,NULL,1,4,2,NULL,'{"text":"Child reply"}');
            INSERT INTO runs VALUES('turn','long',NULL,2,0,1,2,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('r0','long',NULL,'turn',0,NULL,0,4,1,NULL,'{"text":"Beginning"}');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO messages VALUES('r'||$n,'long','r'||($n-1),'turn',$n,NULL,1,4,$n+1,$model,$payload);
            """;
        cmd.Parameters.AddWithValue("$model", Model);
        var number = cmd.Parameters.Add("$n", SqliteType.Integer);
        var payload = cmd.Parameters.Add("$payload", SqliteType.Text);
        for (int n = 1; n <= 300; n++)
        {
            number.Value = n;
            string text = n switch
            {
                4 => "$$" + string.Join("+", Enumerable.Repeat("abc", 48)) + "$$",
                120 => "UniqueSearchPosition",
                _ => $"Message {n}: " + string.Concat(Enumerable.Repeat("variable height ", n % 19 + 1))
            };
            payload.Value = n == 120
                ? JsonSerializer.Serialize(new { text = "UniqueSearchPosition", segments = new[] {
                    new { type = "text", content = "**Excluded** Phone Use\n\nThe final Markdown report is " + text } } })
                : JsonSerializer.Serialize(new { text, segments = new[] { new { type = "text", content = text } } });
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
            VALUES('pages','History pages',1,1,0,'{}');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO runs VALUES('turn'||$n,'pages',CASE WHEN $n>1 THEN 'turn'||($n-1) END,2,0,1,2,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('u'||$n,'pages',CASE WHEN $n>1 THEN 'a'||($n-1) END,'turn'||$n,0,NULL,0,4,$n,NULL,
                CASE WHEN $n=1 THEN '{"text":"Desktop update\nVerify the installed version and preserve settings."}' ELSE '{"text":"Question"}' END);
            INSERT INTO messages VALUES('a'||$n,'pages','u'||$n,'turn'||$n,1,NULL,1,4,$n,$model,$payload);
            """;
        for (int n = 1; n <= 40; n++)
        {
            number.Value = n;
            string text = string.Join("\n\n", Enumerable.Repeat($"**Answer {n}** variable height", n % 8 + 1));
            payload.Value = JsonSerializer.Serialize(new { text, segments = new[] { new { type = "text", content = text } } });
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private async Task CheckHistoryPagesAsync()
    {
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "pages");
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "paged conversation listed");
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var scroll = Find<ScrollViewer>("MessageScroll");
        var column = (StackPanel)scroll.Content!;
        MessageEntrance? Row(string id) => column.Children.OfType<MessageEntrance>().FirstOrDefault(r => (string?)r.Tag == id);
        await UntilAsync(() => scroll.IsEffectivelyEnabled && scroll.Offset.Y > 500 && Row("a40")?.Bounds.Height > 0,
            "paged history opens");
        Check(Lookup<TextBox>("ThreadSearchField") == null, "Changing conversations closes the previous search");
        await Task.Delay(350);
        // Fire both actions in one dispatcher turn. The page read is waiting on
        // Markdown or layout when the explicit tail seek takes ownership.
        scroll.Offset = default;
        await UntilAsync(() => Row("u31")?.Bounds.Height > 0 && scroll.Offset.Y == 0,
            "oldest row ready for page cancellation");
        scroll.RaiseEvent(new PointerWheelEventArgs(scroll, new Pointer(121, PointerType.Mouse, true), window,
            default, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None, new Vector(0, 1)));
        var pending = Find<MessagePageProgress>("OlderPageProgress");
        Check(pending.Active, "earlier history page is awaiting layout");
        Find<Button>("ScrollBottomButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!pending.Active, "explicit tail seek cancels an earlier page before layout");
        await UntilAsync(() => Row("a40")?.Bounds.Height > 0 &&
            scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 1, "tail seek settles");

        // Interrupt the settling motion as a reader would before returning to the top.
        scroll.RaiseEvent(new PointerWheelEventArgs(scroll, new Pointer(120, PointerType.Mouse, true), window,
            default, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None, new Vector(0, 1)));
        SmoothScroll.Stop(scroll);
        scroll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });

        // Crossing the three-page limit evicts the opposite end in both directions.
        foreach (var (id, older) in new[] { ("u31", true), ("u21", true), ("u11", true), ("a30", false) })
        {
            if (older) scroll.Offset = default;
            else scroll.ScrollToEnd();
            await UntilAsync(() => Row(id)?.Bounds.Height > 0 && (older ? scroll.Offset.Y == 0 :
                scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 1), "page edge realized");
            await Task.Delay(200);
            var anchor = Row(id)!;
            double before = scroll.Offset.Y;
            double Y() => anchor.TranslatePoint(default, scroll)?.Y ?? double.PositiveInfinity;
            double start = Y(), worst = 0;
            bool done = false;
            int samples = 0;
            void Observe(TimeSpan time)
            {
                if (done) return;
                samples++;
                worst = Math.Max(worst, Math.Abs(Y() - start));
                window.RequestAnimationFrame(Observe);
            }
            window.RequestAnimationFrame(Observe);
            scroll.RaiseEvent(new PointerWheelEventArgs(scroll, new Pointer(122, PointerType.Mouse, true), window,
                default, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None, new Vector(0, older ? 1 : -1)));
            await UntilAsync(() => Math.Abs(scroll.Offset.Y - before) > 800, "history page inserted");
            await Task.Delay(350);
            done = true;
            Console.WriteLine($"Page {id} samples={samples}, worst drift={worst}");
            Check(samples > 0 && worst <= 1 && Math.Abs(Y() - start) <= 1, "no jump during history paging");
            if (id == "u11")
            {
                // Simulate delayed measurement above the viewport during smooth scrolling.
                var previous = Row("a10")!;
                SmoothScroll.ScrollTo(scroll, scroll.Offset.Y - 160);
                previous.Height = previous.Bounds.Height + 120;
                await Task.Delay(850);
                Console.WriteLine($"Smooth travel={Y() - start}");
                Check(Math.Abs(Y() - start - 160) <= 1, "remeasurement keeps the full scroll distance");
            }
        }

        void Snapshot(string name)
        {
            if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is not { Length: > 0 } directory) return;
            Directory.CreateDirectory(directory);
            window.UpdateLayout();
            using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
            snapshot.Render(window);
            snapshot.Save(Path.Combine(directory, $"{name}-{window.Width}.png"), PngBitmapEncoderOptions.Default);
        }

        var rail = Find<MessageRail>("UserMessageRail");
        Check(rail.Count == 40, "Rail covers the complete selected branch beyond loaded pages");
        Check(column.TranslatePoint(new Point(column.Bounds.Width, 0), window)!.Value.X <=
            rail.TranslatePoint(default, window)!.Value.X + 1, "Navigation lane clears message content");
        var pointer = new Pointer(424, PointerType.Mouse, true);
        var marker = rail.TranslatePoint(new Point(16, MessageRail.Pitch / 2), window)!.Value;
        var prior = scroll.Offset.Y;
        rail.RaiseEvent(new PointerWheelEventArgs(rail, pointer, window, marker, 1,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None, new Vector(0, 30)));
        Check(rail.Offset > 0, "Rail wheel starts without jumping");
        await UntilAsync(() => rail.Offset == 0, "Rail wheel decays to its target");
        Check(scroll.Offset.Y == prior && rail.Preview.IsVisible, "Rail wheel stays inside the rail and shows the preview");
        Snapshot("rail");
        rail.RaiseEvent(new PointerPressedEventArgs(rail, pointer, window, marker, 2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
        await UntilAsync(() => Row("u1")?.TranslatePoint(default, scroll) is { Y: >= 88 and < 108 },
            "Rail restores an evicted page and lands on its first user");
        await Task.Delay(220);
        // Synthetic events do not activate native windows. Auto-scroll intentionally
        // stops as soon as its window loses foreground ownership.
        if (!window.IsActive) window.Activate();
        await UntilAsync(() => window.IsActive, "history window active before middle press");
        var origin = scroll.TranslatePoint(new Point(232, 260), window)!.Value;
        var hitPoint = origin + new Vector(0, 120);
        var client = new Rect(window.ClientSize);
        var scrollArea = new Rect(scroll.TranslatePoint(default, window)!.Value, scroll.Bounds.Size);
        Check(client.Contains(origin) && client.Contains(hitPoint) && scrollArea.Contains(origin) && scrollArea.Contains(hitPoint),
            $"middle pointer path inside scroll and client areas ({origin} to {hitPoint}, scroll={scrollArea}, client={client})");
        scroll.RaiseEvent(new PointerPressedEventArgs(scroll, pointer, window, origin, 3,
            new PointerPointProperties(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed),
            KeyModifiers.None));
        var pointerLayer = Find<AutoScrollCursor>("AutoScrollCursor");
        var neutral = pointerLayer.Cursor;
        Check(pointerLayer.IsEffectivelyVisible && neutral != null && pointerLayer.Direction == 0 &&
            pointerLayer.Child == null && pointer.Captured == pointerLayer, "Middle press uses a circular cursor without a fixed marker");
        Check(!rail.Preview.IsVisible, "Middle mode dismisses the hover card");
        // The hit-test tree is published by the compositor. Pointer capture can scroll
        // the viewport before the first frame containing the cursor layer is visible.
        try
        {
            await UntilAsync(() => window.InputHitTest(origin + new Vector(0, 120)) == pointerLayer,
                "the middle cursor hit surface is presented before release");
        }
        catch (TimeoutException)
        {
            var hit = window.InputHitTest(hitPoint);
            Console.WriteLine($"middle pointer active={window.IsActive} state={window.WindowState} " +
                $"visible={pointerLayer.IsEffectivelyVisible} hitEnabled={pointerLayer.IsHitTestVisible} " +
                $"layer={pointerLayer.Bounds} z={pointerLayer.ZIndex} parent={pointerLayer.Parent?.GetType().Name} " +
                $"origin={origin} hitPoint={hitPoint} client={window.ClientSize} scroll={scroll.Bounds} " +
                $"capture={pointer.Captured?.GetType().Name} hit={hit?.GetType().Name} name={(hit as Control)?.Name}");
            throw;
        }
        prior = scroll.Offset.Y;
        scroll.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, scroll, pointer, window,
            origin + new Vector(0, 120), 4, new PointerPointProperties(RawInputModifiers.MiddleMouseButton,
                PointerUpdateKind.Other), KeyModifiers.None));
        await UntilAsync(() => scroll.Offset.Y > prior + 24, "Middle drag scrolls down while held");
        scroll.RaiseEvent(new PointerReleasedEventArgs(scroll, pointer, window, origin, 5,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.MiddleButtonReleased),
            KeyModifiers.None, MouseButton.Middle));
        Check(pointerLayer.IsEffectivelyVisible && pointer.Captured == null &&
            window.InputHitTest(origin + new Vector(0, 120)) == pointerLayer,
            "Release keeps the cursor active over chat content without capture");
        var down = pointerLayer.Cursor;
        Check(down != null && down != neutral && pointerLayer.Direction == 1, "Down chevron replaces the circle");
        Snapshot("middle");
        if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is { Length: > 0 } directory)
        {
            using var strip = new RenderTargetBitmap(new PixelSize(432, 144));
            using (var dc = strip.CreateDrawingContext())
            {
                dc.FillRectangle((Avalonia.Media.IBrush)window.FindResource("Surface")!, new Rect(0, 0, 432, 144));
                int[] directions = [0, -1, 1];
                for (int i = 0; i < directions.Length; i++)
                {
                    using var image = pointerLayer.RenderCursor(directions[i], 3);
                    dc.DrawImage(image, new Rect(18 + i * 144, 18, 108, 108));
                }
            }
            strip.Save(Path.Combine(directory, $"cursors-{window.Width}.png"), PngBitmapEncoderOptions.Default);
        }
        void Move(int y) => scroll.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, scroll, pointer, window,
            origin + new Vector(0, y), 6, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
        Move(8);
        Check(pointerLayer.Cursor == neutral && pointerLayer.Direction == 0, "The circle returns inside the neutral zone");
        Move(0);
        double atRest = scroll.Offset.Y;
        await UntilAsync(() => scroll.Offset.Y > atRest && pointerLayer.Cursor == neutral, "Neutral zone slows to rest with exponential decay");
        Move(-90);
        await UntilAsync(() => scroll.Offset.Y < atRest && pointerLayer.Direction == -1 &&
            pointerLayer.Cursor != null && pointerLayer.Cursor != neutral && pointerLayer.Cursor != down, "Unheld pointer scrolls upward");
        Snapshot("middle-up");
        void Press(RawInputModifiers button, PointerUpdateKind kind) =>
            scroll.RaiseEvent(new PointerPressedEventArgs(scroll, pointer, window, origin, 7,
                new PointerPointProperties(button, kind), KeyModifiers.None));
        foreach (var (button, kind) in new[]
        {
            (RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed),
            (RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            (RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed)
        })
        {
            if (!pointerLayer.IsEffectivelyVisible) Press(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed);
            Check(pointerLayer.IsEffectivelyVisible, "Middle mode armed");
            Press(button, kind);
            Check(!pointerLayer.IsEffectivelyVisible && pointerLayer.Cursor == null && pointer.Captured == null,
                $"{button} exits without rearming");
        }
    }

    private async Task DeleteFamilyAsync(DesktopRuntime runtime, bool narrow)
    {
        if (narrow) Click("DrawerToggle");
        var list = Find<DrawerList>("ConversationList");
        ConversationRow? ParentRow() => list.Children.OfType<ConversationRow>().FirstOrDefault(row => row.Tag is "parent");
        await UntilAsync(() => ParentRow() is { IsEffectivelyVisible: true }, "parent available before deletion");
        ParentRow()!.Row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<Border>("UserBubble")?.Tag is "parent-user" &&
            !Find<ConversationCover>("ConversationCover").Active, "family selected before deletion");
        Click("MoreButton");
        ClickMenuItem(await MenuAsync("delete from the selected chat"), "DeleteChatMenu");
        await UntilAsync(() => Lookup<Button>("ConfirmConversationDelete") is { IsLoaded: true }, "delete dialog ready");
        Click("ConfirmConversationDelete");
        await UntilAsync(() => Lookup<Button>("ConfirmConversationDelete") == null &&
            Find<Control>("Welcome").IsVisible && !list.TryGetTop("parent", out _), "deleted family leaves the drawer");
        Check(ParentRow() == null && list.TryGetTop("pages", out _) &&
            runtime.Store.ReadChatHeader("parent") == null && runtime.Store.ReadChatHeader("child") == null,
            "drawer and store agree after deleting the selected family, retaining other conversations");
    }

    private async Task CheckLivePlanAsync()
    {
        async Task<FakeProvider.Response> Update(FakeProvider.Response response, string id, params PlanTodo[] todos)
        {
            var arguments = JsonSerializer.Serialize(new { todos }, JsonSerializerOptions.Web);
            await response.PushAsync(new { tool_calls = new[] { new { index = 0, id, type = "function",
                function = new { name = "todo_update", arguments } } } });
            await response.EndToolsAsync();
            return await provider.NextAsync().WaitAsync(Limit);
        }

        await using var first = await SendAsync();
        await using var second = await Update(first, "one", new PlanTodo("Draft"));
        await UntilAsync(() => Lookup<Button>("TodoCapsule") is { IsEffectivelyVisible: true }, "todo appears during generation");
        Click("TodoCapsule");
        bool Shows(string value) => Lookup<StackPanel>("DetailContent")?.GetVisualDescendants()
            .OfType<SelectableTextBlock>().Any(t => t.Text == value) == true;
        await UntilAsync(() => Shows("Draft"), "initial plan shown");
        await using var third = await Update(second, "two", new PlanTodo("Review", "in_progress"));
        await UntilAsync(() => Shows("Review") && !Shows("Draft"), "same-count todo updates inside open sheet");
        await using var fourth = await Update(third, "three", new PlanTodo("Review", "completed"));
        await UntilAsync(() => Find<TextBlock>("DetailStats").Text == "1 / 1" &&
            Find<Button>("TodoCapsule").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 / 1"),
            "progress updates on sheet and capsule before generation ends");
        await using var last = await Update(fourth, "four");
        await UntilAsync(() => !Find<Control>("DetailLayer").IsVisible && Lookup<Button>("TodoCapsule") == null,
            "clearing todos dismisses stale plan");
        await last.FinishAsync("Done.");
    }

    private async Task CheckLongTurnAsync()
    {
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "long");
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "long conversation listed");
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var scroll = Find<ScrollViewer>("MessageScroll");
        var column = (StackPanel)scroll.Content!;
        IEnumerable<MessageEntrance> Rows() => column.Children.OfType<MessageEntrance>();
        MessageEntrance? Row(string id) => Rows().FirstOrDefault(r => (string?)r.Tag == id);
        bool Visible(string id) => Row(id) is { } row && row.TranslatePoint(default, scroll) is { } p &&
            p.Y + row.Bounds.Height > 60 && p.Y < scroll.Viewport.Height - 160;
        bool Bottom() => scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 2;
        await UntilAsync(() => scroll.IsEffectivelyEnabled && scroll.Offset.Y > 10000 && Bottom() &&
            Row("r300")?.Bounds.Height > 0, "long turn opens at the tail");
        await Task.Delay(120);
        Console.WriteLine($"Long turn realized {Rows().Count()}/301 rows with {column.Children.Count} column children");
        Check(Rows().Count() < 60 && Row("r120") is null && column.Children.Count < 70,
            "a long turn keeps only viewport controls and gap spacers");
        WeakReference[] observed = Rows().Where(r => r.Tag is not ("r0" or "r300")).Select(r => new WeakReference(r)).ToArray();
        scroll.Offset = default;
        await UntilAsync(() => Visible("r1") && Lookup<ScrollViewer>("MarkdownMathViewport")?.Extent.Width > 1000,
            "jump to first row realizes the formula");
        var selection = Row("r3")!.GetVisualDescendants().OfType<SearchableTextBlock>().First();
        selection.SelectAll();
        Find<ScrollViewer>("MarkdownMathViewport").Offset = new Vector(220, 0);
        window.UpdateLayout();
        scroll.Offset = new Vector(0, scroll.Extent.Height * .65);
        await UntilAsync(() => Row("r4") == null && Rows().Any(r => r.Bounds.Contains(
            new Point(20, scroll.Offset.Y + 200))), "jump into estimated region replaces old controls");
        await Task.Delay(160);
        Check(selection.IsAttachedToVisualTree() && selection.SelectedText.Contains("Message 3:"),
            "selected text stays attached outside the viewport");
        selection.SelectionEnd = selection.SelectionStart;
        // The compositor can retain an entire outgoing batch through its pending frame.
        // Allow those callbacks to drain without relaxing the collection threshold.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (observed.Count(r => r.IsAlive) < observed.Length / 2) break;
            Console.WriteLine($"Tail after GC {attempt + 1}: {observed.Count(r => r.IsAlive)} alive, " +
                $"{observed.Count(r => r.Target is MessageEntrance { Parent: not null })} still parented");
            await Task.Delay(100);
        }
        Console.WriteLine($"Long turn released {observed.Count(r => !r.IsAlive)}/{observed.Length} sampled visual trees");
        Check(observed.Length > 2 && observed.Count(r => r.IsAlive) < observed.Length / 2,
            "detached tail visual trees are collectible");
        scroll.Offset = default;
        await UntilAsync(() => Lookup<ScrollViewer>("MarkdownMathViewport")?.Offset.X > 210,
            "returning to a recycled formula restores horizontal offset");

        Click("MoreButton");
        ClickMenuItem(await MenuAsync("open long conversation menu"), "ThreadSearchMenu");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") != null, "thread search appears");
        var retired = Find<ConversationSearchBar>("ThreadSearchBar");
        var oldBack = Find<Button>("ThreadSearchBack");
        retired.Field.Text = "variable";
        Click("ThreadSearchBack");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") == null, "interrupt a frequent query");
        Click("MoreButton");
        ClickMenuItem(await MenuAsync("reopen long conversation menu"), "ThreadSearchMenu");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") != null, "search reopens");
        var current = Find<ConversationSearchBar>("ThreadSearchBar");
        current.Field.Text = "uniquesearchPOSITION";
        oldBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        retired.Field.Text = "Message";
        retired.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Lookup<ConversationSearchBar>("ThreadSearchBar") == current && current != retired,
            "Retired toolbar events cannot dismiss or restart a new visit");
        await UntilAsync(() => Visible("r120") && Row("r120")?.TranslatePoint(default, scroll)?.Y is > 225 and < 420 &&
            Find<TextBlock>("ThreadSearchCount").Text == "1/1",
            "search jumps to a previously unrealized row");
        var highlighted = Row("r120")!.GetVisualDescendants().OfType<SearchableTextBlock>()
            .SelectMany(t => t.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? [])
            .Where(run => run.Background is Avalonia.Media.ISolidColorBrush ink && ink.Color.R == 255)
            .Select(run => run.Text);
        Check(string.Concat(highlighted) == "UniqueSearchPosition", "highlight matches rendered answer despite stale payload text");
        Click("ThreadSearchBack");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") == null, "leave thread search");
        Check(!highlighted.Any() && Row("r120")!.GetVisualDescendants().OfType<MarkdownView>()
                .Any(view => !view.HtmlSearchActive && view.Source.Contains("UniqueSearchPosition")),
            "Dismissal restores the original answer and leaves no highlighted runs");
        window.Width = 540;
        await Task.Delay(200);
        Check(Rows().Count() < 65 && Visible("r120"), "resize preserves the reading anchor");
        scroll.ScrollToEnd();
        await UntilAsync(() => Row("r299")?.Bounds.Height > 0 && Bottom(), "tail can be reached after reflow");
        scroll.Offset = new Vector(0, scroll.Offset.Y * .5);
        await Task.Delay(200);
        Check(!Bottom(), "moving away releases the retained end");
        window.Width = 640;
        scroll.ScrollToEnd();
        await Task.Delay(200);
        await UntilAsync(() => Row("r299")?.Bounds.Height > 0 && Bottom(), "end jump survives pending resize");
        window.Width = 540;
        await Task.Delay(200);
        await UntilAsync(Bottom, "end remains anchored after rows expand again");
        Check(provider.Requests == 0, "Virtualizing history does not start requests");
        await UntilAsync(() => Lookup<Button>("RegenerateMessage") is { IsEffectivelyEnabled: true }, "regenerate enabled");
        Click("RegenerateMessage");
        await using var response = await provider.NextAsync().WaitAsync(Limit);
        await response.PushAsync(new { content = "Regenerated response\n\n" });
        await UntilAsync(() => Row("r300") == null, "old branch retires");
        await response.PushAsync(new { content = string.Join("\n\n", Enumerable.Repeat("A long new reply.", 46)) });
        await UntilAsync(() => scroll.Extent.Height > 1500 && Bottom(), "regeneration follows new content");
        await response.FinishAsync("Settled.");
        await UntilAsync(() => Lookup<Button>("PreviousBranch") is { IsEffectivelyEnabled: true }, "previous branch enabled");
        var cover = Find<ConversationCover>("ConversationCover");
        var edges = new List<bool>();
        void Edge() => edges.Add(cover.Active);
        double peak = 0;
        void Observe(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Visual.OpacityProperty) peak = Math.Max(peak, cover.Opacity);
        }
        cover.Changed += Edge;
        cover.PropertyChanged += Observe;
        try
        {
            Click("PreviousBranch");
            await UntilAsync(() => !cover.Active && scroll.IsEffectivelyEnabled && Visible("r0") && Visible("r1") &&
                Row("r300") != null && Row("r120") == null, "return to the long branch positions its user anchor");
            Check(edges.SequenceEqual([true, false]) && peak >= .999 && !cover.IsVisible,
                "sibling switch has one fully opaque cover through the long branch layout");
        }
        finally
        {
            cover.Changed -= Edge;
            cover.PropertyChanged -= Observe;
        }
    }
}
