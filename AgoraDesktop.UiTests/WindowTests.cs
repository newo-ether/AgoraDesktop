using System.Diagnostics;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

// A real desktop lifetime without App's production data path, tray or system credential store.
public sealed class TestApplication : Application
{
    [STAThread]
    public static int Main()
    {
        if (!Environment.UserInteractive || (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))))
        {
            Console.Error.WriteLine("This test requires a desktop session.");
            return 2;
        }
        return DesktopPlatform.Current.Configure(AppBuilder.Configure<TestApplication>().UsePlatformDetect()).WithInterFont()
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    public override void Initialize()
    {
        AgoraFontCollection.Register();
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        var source = new Uri("avares://AgoraDesktop/");
        foreach (string file in new[] { "MaterialStyles", "PreviewStyles" })
            Styles.Add(new StyleInclude(source) { Source = new Uri(source, $"Styles/{file}.axaml") });
    }

    private static void CheckVariableFont()
    {
        var family = new FontFamily("fonts:Agora#Mi Outfit");
        ushort previous = 0;
        foreach (var weight in new[] { 200, 300, 400, 500, 600, 700 })
        {
            var typeface = new Typeface(family, weight: (FontWeight)weight);
            if (!FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphs) ||
                glyphs.FamilyName != "Mi Outfit" || (int)glyphs.Weight != weight ||
                !glyphs.CharacterToGlyphMap.TryGetGlyph('中', out _) ||
                !glyphs.CharacterToGlyphMap.TryGetGlyph('A', out var id) ||
                !glyphs.TryGetHorizontalGlyphAdvance(id, out var width) || width <= previous)
                throw new InvalidDataException($"Mi Outfit failed at {weight}.");
            Console.WriteLine($"Mi Outfit {weight} advance {width}");
            previous = width;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        LinuxHtmlBrowser.EnableFixtures = true;
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        desktop.Startup += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                bool branchOnly = Environment.GetCommandLineArgs().Contains("--branch-admission");
                if (branchOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await WindowTests.CheckBranchAdmissionAsync(desktop);
                    if (branchOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool modelContextOnly = Environment.GetCommandLineArgs().Contains("--model-context");
                if (modelContextOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await WindowTests.CheckModelContextAsync(desktop, 1280);
                    await WindowTests.CheckModelContextAsync(desktop, 480);
                    if (modelContextOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool pickersOnly = Environment.GetCommandLineArgs().Contains("--task-pickers");
                if (pickersOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await WindowTests.CheckTaskPickersAsync(desktop, 1280);
                    await WindowTests.CheckTaskPickersAsync(desktop, 480);
                    if (pickersOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                await WindowTests.CheckReadingControlsAsync();
                if (Environment.GetCommandLineArgs().Contains("--inline-preview"))
                {
                    await WindowTests.CheckHtmlPreviewAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--reading-controls"))
                {
                    await WindowTests.CheckVisionAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--markdown-media"))
                {
                    await WindowTests.CheckMarkdownMediaAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--markdown-parity"))
                {
                    await WindowTests.CheckSelectionFillAsync();
                    await WindowTests.CheckFormulaAndScrollAsync();
                    await WindowTests.CheckMarkdownEdgesAsync();
                    await WindowTests.CheckMarkdownParityAsync();
                    await WindowTests.CheckMarkdownMediaAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--chat-history"))
                {
                    await WindowTests.CheckMessageVirtualizationAsync(desktop);
                    desktop.Shutdown(0);
                    return;
                }
                bool languagesOnly = Environment.GetCommandLineArgs().Contains("--languages");
                if (languagesOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await WindowTests.CheckLanguagesAsync(desktop);
                    if (languagesOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool remoteOnly = Environment.GetCommandLineArgs().Contains("--remote-settings");
                bool alertsOnly = Environment.GetCommandLineArgs().Contains("--notifications");
                if (Environment.GetCommandLineArgs().Contains("--settings-sizes"))
                {
                    foreach (var width in new[] { 800, 839, 840, 960, 961, 1600 })
                    {
                        await WindowTests.CheckNotificationsAsync(desktop, width);
                        await WindowTests.CheckRemoteSettingsAsync(desktop, width);
                    }
                    desktop.Shutdown(0);
                    return;
                }
                if (alertsOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await WindowTests.CheckNotificationsAsync(desktop, 480);
                    await WindowTests.CheckNotificationsAsync(desktop, 1280);
                    if (alertsOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (remoteOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    WindowTests.CheckFiloCodes();
                    // Finish in English before the existing English catalog and geometry checks.
                    await WindowTests.CheckRemoteSettingsAsync(desktop, 480);
                    await WindowTests.CheckRemoteSettingsAsync(desktop, 1280);
                    if (remoteOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (Environment.GetCommandLineArgs().Contains("--peer-list"))
                {
                    await WindowTests.RunPeerListAsync(desktop, 1280);
                    await WindowTests.RunPeerListAsync(desktop, 480);
                    desktop.Shutdown(0);
                    return;
                }
                await WindowTests.CheckStatisticsAsync();
                if (Environment.GetCommandLineArgs().Contains("--statistics"))
                {
                    desktop.Shutdown(0);
                    return;
                }
                CheckVariableFont();
                await WindowTests.CheckSelectionFillAsync();
                await WindowTests.CheckSyncMenuKeepOpenAsync();
                await WindowTests.CheckFormulaAndScrollAsync();
                await WindowTests.CheckMarkdownEdgesAsync();
                await WindowTests.CheckMarkdownParityAsync();
                await WindowTests.CheckCrossfadeAsync();
                await WindowTests.CheckVoiceSpectrumAsync();
                await WindowTests.CheckVisionAsync();
                await WindowTests.CheckHtmlPreviewAsync();
                await WindowTests.CheckPreviewImagesAsync();
                await WindowTests.CheckMarkdownMediaAsync();
                await WindowTests.CheckThinkingSwitchAsync(desktop, 1280);
                await WindowTests.CheckThinkingSwitchAsync(desktop, 480);
                await WindowTests.RunAsync(desktop, 1280);
                await WindowTests.RunAsync(desktop, 480);
                await WindowTests.RunPeerListAsync(desktop, 1280);
                await WindowTests.RunPeerListAsync(desktop, 480);
                await WindowTests.CheckMessageVirtualizationAsync(desktop);
                desktop.Shutdown(0);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                desktop.Shutdown(1);
            }
        });
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed partial class WindowTests(MainWindow window, FakeProvider provider)
{
    internal const string Model = "GPT 6.3 Astra";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-UiTest-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            bool narrow = width == 480;
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [Model]);
            runtime.SetEnabledModels([new("OpenAI", Model)]);
            runtime.Settings.Update(root =>
            {
                root["themeMode"] = narrow ? "DARK" : "LIGHT";
                root["appLanguage"] = narrow ? "zh" : "en";
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = Model;
                root["thinkingEnabled"] = true;
                root["contextCompactEnabled"] = true;
                root["thinkingSegmentDisplayMode"] = "bottom_sheet";
                root["titleGenerationEnabled"] = false;
                root["desktopAutoUpdateCheck"] = false;
            });
            SeedImageTool(runtime.Paths);
            var reporter = new DesktopCrashReporter(runtime.Paths.Root);
            reporter.TryWrite(new InvalidOperationException("private crash fixture"));
            var window = new MainWindow(runtime) { Width = width, MinWidth = width, Height = narrow ? 720 : 800 };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                var tests = new WindowTests(window, provider);
                await tests.CrashPreviewAsync(reporter);
                await tests.UntilAsync(() => tests.Find<Control>("Welcome").IsVisible, "Welcome is visible");
                if (!narrow)
                {
                    await tests.IdleSpinnersAsync();
                    await tests.DialogMotionAsync();
                }
                await tests.VoiceBarAsync();
                if (!narrow) await tests.StreamingCardsAsync(runtime);
                await tests.ComposerAsync();
                tests.CheckComposerEdges();
                await tests.ComposerDropAsync(runtime);
                await tests.TextFieldMenuAsync();
                await tests.ThoughtAsync();
                await tests.CompactAsync(narrow);
                await tests.NewChatAsync();
                if (narrow) runtime.Settings.Update(root => root["toolCallDisplayMode"] = "timeline");
                await tests.ToolAsync(narrow);
                await tests.ImageToolAsync(narrow);
                if (!narrow)
                {
                    runtime.Settings.Update(root => root["localShellEnabled"] = true);
                    await tests.AttachmentDefaultsAsync(runtime);
                    await tests.ModelInputStabilityAsync();
                    await tests.ImageSettingsAsync(runtime);
                    await tests.ShellDevicesAsync(runtime);
                    await runtime.SetMcpToolsEnabledAsync(true);
                    await tests.McpTransportAsync();
                    await runtime.SetMcpToolsEnabledAsync(false);
                    await tests.OpenCodeAsync(runtime);
                    await tests.AboutAsync();
                }
                Check(provider.Requests == 4, "only the expected model requests were made");
                if (!narrow)
                {
                    runtime.Settings.Update(root => root["titleGenerationEnabled"] = true);
                    var config = runtime.ReadChatModels("OpenAI:" + Model).Configuration!;
                    var run = await runtime.SendAsync("auto-title", "A first message", config);
                    await (await provider.NextAsync().WaitAsync(Limit)).FinishAsync("A first reply");
                    await run!.Completion.WaitAsync(Limit);
                    await (await provider.NextAsync().WaitAsync(Limit)).FinishAsync("Fixture title");
                    await tests.UntilAsync(() => runtime.Store.ReadChatHeader("auto-title")?.Title == "Fixture title",
                        "first persisted reply automatically generates its title");
                    if (OperatingSystem.IsWindows())
                    {
                        await Task.Run(() =>
                        {
                            if (!OperatingSystem.IsWindows()) return;
                            WindowsNotifications.Deliver("fixture", "A & B", validateOnly: true);
                            WindowsNotifications.Deliver("fixture", null, validateOnly: true);
                        });
                        Check(WindowsNotifications.Group("a") != WindowsNotifications.Group("b"),
                            "Windows creates separate toast groups without showing or removing a real notification");
                    }
                }
            }
            finally { window.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private T? Lookup<T>(string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

    private T Find<T>(string name) where T : Control =>
        Lookup<T>(name) ?? throw new InvalidOperationException($"Missing {name}");

    private void Click(string name)
    {
        var button = Find<Button>(name);
        if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible)
            throw new InvalidOperationException($"Unavailable button {name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Check(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private async Task UntilAsync(Func<bool> condition, string label)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > Limit) throw new TimeoutException($"{label} at {window.Width}px");
            await Task.Delay(12);
        }
        Console.WriteLine($"PASS {window.Width}px {label}");
    }

    private async Task CrashPreviewAsync(DesktopCrashReporter reporter)
    {
        await UntilAsync(() => Lookup<Button>("CrashDetails") is { IsEffectivelyVisible: true, Bounds.Height: > 0 },
            "crash report waits for a choice");
        var copy = Find<Button>("CrashCopy");
        Check(Lookup<SelectableTextBlock>("CrashTrace")?.IsEffectivelyVisible != true &&
            !copy.IsEffectivelyVisible, "report starts folded");
        Click("CrashDetails");
        await UntilAsync(() => Lookup<SelectableTextBlock>("CrashTrace") is { IsEffectivelyVisible: true, Bounds.Height: > 0 }
            && copy.IsEffectivelyVisible,
            "report preview and copy appear together");
        var trace = Find<SelectableTextBlock>("CrashTrace");
        Check(trace.Text is { Length: > 0 } text && !text.Contains("private crash fixture") &&
            text == DesktopCrashReporter.SubmissionJson(reporter.PendingReport()!, AppIdentity.Name),
            "preview shows the exact sanitized submission");
        Click("CrashDetails");
        Check(!trace.IsEffectivelyVisible && !copy.IsEffectivelyVisible, "report folds again");
        Click("CrashDismiss");
        await UntilAsync(() => !File.Exists(reporter.PendingPath) && Lookup<Button>("CrashDismiss") == null,
            "declining clears the pending report");
        Check(provider.Requests == 0, "viewing and declining did not post a report");
    }

    private async Task DialogMotionAsync()
    {
        var dialog = new WebPageDialog("Nested list", false);
        var host = new Window { Content = dialog, Width = 520, Height = 420, ShowInTaskbar = false };
        host.Show(window);
        try
        {
            var rows = new StackPanel();
            var viewport = new ScrollViewer { Height = 180, Content = rows };
            dialog.Section.Children.Add(viewport);
            var label = new WebCrossfadeText("Before", 14, 20, FontWeight.Medium);
            rows.Children.Add(label);
            var check = new MaterialCheckBox(false) { Classes = { "modelCheck" }, IsChecked = false };
            rows.Children.Add(check);
            var trust = new MaterialCheckBox { Content = "Always allow this server" };
            rows.Children.Add(trust);
            var sample = new TextBlock { Text = "A中", FontFamily = AgoraFontCollection.Code };
            rows.Children.Add(sample);
            rows.Children.Add(new Border { Height = 900 });
            await UntilAsync(() => viewport.Extent.Height > 800, "late dialog list laid out");
            var families = sample.TextLayout.TextLines.SelectMany(line => line.TextRuns)
                .OfType<Avalonia.Media.TextFormatting.ShapedTextRun>()
                .Select(run => run.GlyphRun.GlyphTypeface.FamilyName).ToArray();
            Check(families.SequenceEqual(new[] { "JetBrains Mono", "Mi Outfit" }),
                "code font fallback: " + string.Join(",", families));
            var icons = new[] { "time", "date", "sent_time", "active_memory", "memory_catalog", "skill_catalog", "prompt", "current_model_id" }
                .Select(DesktopPromptEditor.VariableIcon).Distinct().ToArray();
            Check(icons.Length == 8 && icons.All(icon => StreamGeometry.Parse(icon).Bounds.Width > 0), "prompt variable glyphs");
            check.Focus();
            check.IsChecked = true;
            Check(check.IsFocused && check.GetVisualDescendants().OfType<WebIcon>().Single(i => i.Name == "ChoiceCheck").Clip != null,
                "mounted model checkbox animates without dropping focus");
            var tick = trust.GetVisualDescendants().OfType<WebIcon>().Single(i => i.Name == "ChoiceCheck");
            trust.IsChecked = true;
            Check(tick.Clip != null, "approval animates the shared checkbox");
            trust.IsChecked = false;
            trust.IsChecked = true;
            await UntilAsync(() => tick.Clip == null && tick.IsVisible, "fast checkbox reversal finishes checked");
            label.Update("After");
            await UntilAsync(() => label.IsBlending, "crossfade uses an isolated vector layer");
            Check(!label.GetVisualDescendants().OfType<Image>().Any() && label.ClipToBounds,
                "tool text is clipped without bitmap scaling during resize");
            rows.RaiseEvent(new PointerWheelEventArgs(rows, new Pointer(121, PointerType.Mouse, true), host,
                default, 1, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None, new Vector(0, -1)));
            Check(viewport.Offset.Y == 0, "dialog wheel defers displacement to frames");
            await UntilAsync(() => viewport.Offset.Y > 0 && !label.IsTransitioning, "dialog wheel moves nested list");
        }
        finally { host.Close(); }
    }

    private async Task ComposerAsync()
    {
        var area = Find<Control>("ComposerTravel");
        var expand = Find<Button>("ExpandComposer");
        await UntilAsync(() => area.Bounds.Height > 0, "input layout");
        await UntilAsync(() => Find<Control>("Welcome").RenderTransform is ScaleTransform { ScaleX: 1 } &&
            Find<Control>("Welcome").Opacity == 1, "initial layout settled");
        var initial = area.Bounds.Height;
        Click("ExpandComposer");
        await UntilAsync(() => area.Bounds.Height > 200 && Find<Control>("ComposerOuterSpacer").Height == 0,
            "expanded");
        var expanded = area.Bounds.Height;
        Click("CollapseComposer");
        await UntilAsync(() => area.Bounds.Height > initial && area.Bounds.Height < expanded &&
            expand.Opacity is > 0 and < 1, "input height and icon opacity animate together");
        await UntilAsync(() => area.Bounds.Height == initial && expand.Opacity == 1, "collapsed");
        var draft = Find<TextBox>("DraftInput");
        draft.Text = string.Concat(Enumerable.Repeat("A very long draft line\n", 120));
        await UntilAsync(() => draft.Bounds.Height >= 161, "long draft scrolls");
        Click("ExpandComposer");
        await UntilAsync(() => draft.Bounds.Height > 200 && Find<Control>("ComposerOuterSpacer").Height == 0, "expanded long draft");
        var controls = Find<Control>("VoiceComposerHost");
        Check(controls.TranslatePoint(default, window)!.Value.Y + controls.Bounds.Height <= window.ClientSize.Height,
            "expanded action row remains inside the window");
        Click("CollapseComposer");
        await UntilAsync(() => draft.Bounds.Height > 162 && expand.Opacity is > 0 and < 1, "draft shrinks with its card");
        await UntilAsync(() => draft.MaxHeight == 162 && draft.Bounds.Height <= 162, "long draft collapsed");
        draft.Text = "";
    }
    private async Task TextFieldMenuAsync()
    {
        var input = Find<TextBox>("DraftInput");
        input.Text = "alpha beta";
        input.SelectionStart = 0; input.SelectionEnd = 5;
        input.RaiseEvent(new ContextRequestedEventArgs());
        var boxMenu = await MenuAsync("composer text menu");
        Check(boxMenu.Items.Select(item => item.Name).SequenceEqual(new[] { "TextFieldCut", "TextFieldCopy", "TextFieldPaste", "TextFieldSelectAll" }),
            "text box menu entries");
        Check(input.SelectionStart == 0 && input.SelectionEnd == 5, "text box selection kept while menu opens");
        ClickMenuItem(boxMenu, "TextFieldSelectAll");
        await UntilAsync(() => !window.GetVisualDescendants().OfType<WebMoreMenu>().Any(), "composer text menu closed");
        Check(input.SelectionStart == 0 && input.SelectionEnd == "alpha beta".Length, "select all from text box menu");
        input.Text = "";
        var shell = Find<Grid>("Shell");
        var probe = new SelectableTextBlock { Name = "TextFieldMenuProbe", Text = "alpha beta", Width = 220, Height = 32,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, ZIndex = 100 };
        shell.Children.Add(probe);
        try
        {
            await UntilAsync(() => probe.Bounds.Width == 220 && probe.Bounds.Height == 32, "probe text layout");
            probe.Focus();
            await UntilAsync(() => probe.IsFocused, "probe focus");
            probe.SelectionStart = 0; probe.SelectionEnd = 5;
            var local = new Point(60, 12);
            var clickWindow = probe.TranslatePoint(local, window) ?? local;
            probe.RaiseEvent(ContextAt(probe, local));
            var textMenu = await MenuAsync("selectable text menu");
            Check(textMenu.Items.Select(item => item.Name).SequenceEqual(new[] { "TextFieldCopy", "TextFieldSelectAll" }),
                "selectable text menu entries");
            Check(probe.SelectionStart == 0 && probe.SelectionEnd == 5, "selectable text selection kept while menu opens");
            var origin = textMenu.Surface.TranslatePoint(new Point(0, 0), window) ?? default;
            Check(Math.Abs(origin.X - clickWindow.X) < 2 && Math.Abs(origin.Y - clickWindow.Y) < 2, "menu opens at pointer");
            ClickMenuItem(textMenu, "TextFieldSelectAll");
            await UntilAsync(() => !window.GetVisualDescendants().OfType<WebMoreMenu>().Any(), "selectable text menu closed");
            Check(probe.SelectionStart == 0 && probe.SelectionEnd == "alpha beta".Length, "select all from selectable text menu");
        }
        finally { shell.Children.Remove(probe); }
    }
    private async Task<WebMoreMenu> MenuAsync(string label)
    {
        WebMoreMenu? menu = null;
        await UntilAsync(() => (menu = window.GetVisualDescendants().OfType<WebMoreMenu>().FirstOrDefault()) is not null, label);
        return menu!;
    }
    private static void ClickMenuItem(WebMoreMenu menu, string name)
    {
        var button = menu.Items.FirstOrDefault(item => item.Name == name) ?? throw new InvalidOperationException($"Missing menu item {name}");
        if (!button.IsEffectivelyEnabled) throw new InvalidOperationException($"Disabled menu item {name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private ContextRequestedEventArgs ContextAt(Control target, Point local)
    {
        var windowPoint = target.TranslatePoint(local, window) ?? local;
        var pointerArgs = new PointerEventArgs(null, target, new Pointer(1, PointerType.Mouse, true), window, windowPoint, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None);
        return new ContextRequestedEventArgs(pointerArgs);
    }

    private async Task<FakeProvider.Response> SendAsync()
    {
        Find<TextBox>("DraftInput").Text = "Review this example.";
        await UntilAsync(() => Find<Button>("SendButton").IsEffectivelyEnabled, "send enabled");
        Click("SendButton");
        return await provider.NextAsync().WaitAsync(Limit);
    }

    private StackPanel Details => Find<StackPanel>("DetailContent");
    private async Task CloseDetailsAsync()
    {
        Click("CloseDetails");
        await UntilAsync(() => !Find<Control>("DetailLayer").IsVisible, "details closed");
    }

    private async Task ThoughtAsync()
    {
        await using var response = await SendAsync();
        string first = string.Join("\n\n", Enumerable.Repeat("First line.", 50));
        await response.PushAsync(new { reasoning_content = first });
        await UntilAsync(() => Lookup<Button>("ThinkingGroup") != null, "thinking preview");
        var header = Find<Button>("ThinkingGroup");
        int detachments = 0;
        header.DetachedFromVisualTree += (_, _) => detachments++;
        Click("ThinkingGroup");
        await UntilAsync(() => Lookup<Button>("DetailListItem") != null, "list opened");
        Click("DetailListItem");
        var markdown = Details.Children.OfType<MarkdownView>().Single();
        await UntilAsync(() => markdown.IsStreaming && markdown.Source == first, "live thought");
        var scroll = Find<ScrollViewer>("DetailScroll");
        await UntilAsync(() => scroll.Extent.Height - scroll.Viewport.Height > 180, "thought scrollable");
        scroll.Offset = new Vector(0, 100);
        await response.PushAsync(new { reasoning_content = " Second line." });
        await UntilAsync(() => markdown.IsLoaded && markdown.Source == first + " Second line.", "same thought updated");
        Check(detachments == 0 && header == Find<Button>("ThinkingGroup"), "streaming thought keeps its mounted header");
        await markdown.RenderCompletion.WaitAsync(Limit);
        Check(Math.Abs(scroll.Offset.Y - 100) < 1, "thought kept scroll offset");
        var answer = string.Join("\n\n", Enumerable.Repeat("Example answer.", 60));
        await response.FinishAsync(answer);
        await UntilAsync(() => !markdown.IsStreaming && markdown.IsLoaded, "thought settled in place");
        await markdown.RenderCompletion;
        await UntilAsync(() => Math.Abs(Find<Control>("DetailSurface").Height - window.ClientSize.Height * .45) < .01,
            "detail viewport reached its resting height");
        await CheckDragSelectionAsync(window, scroll, markdown);
        Click("DetailBack");
        await UntilAsync(() => Lookup<Button>("DetailListItem") != null, "returned to the group");
        await CloseDetailsAsync();
        var messages = Find<ScrollViewer>("MessageScroll");
        MarkdownView? Answer() => messages.GetVisualDescendants().OfType<MarkdownView>()
            .FirstOrDefault(v => v.IsLoaded && !v.IsStreaming && v.Source == answer);
        await UntilAsync(() => Answer() != null && !Find<Control>("DetailLayer").IsVisible, "answer settled");
        var body = Answer()!;
        await body.RenderCompletion;
        await CheckDragSelectionAsync(window, messages, body);
    }

    private async Task CompactAsync(bool narrow)
    {
        Click("ToolsButton");
        await UntilAsync(() => Lookup<Button>("ComposerCompactMenu") is { IsEffectivelyEnabled: true }, "compact available");
        Click("ComposerCompactMenu");
        await UntilAsync(() => Lookup<Button>("StartCompact") != null, "compact editor");
        Check(Find<TextBox>("CompactRetain").Text == "0", "retain default");
        if (narrow) Find<TextBox>("CompactRetain").Text = "8";
        Click("StartCompact");
        await using var response = await provider.NextAsync().WaitAsync(Limit);
        await UntilAsync(() => Lookup<Button>("CompactPill") != null, "compact started");
        Click("CompactPill");
        var pending = Find<TextBlock>("CompactPending");
        await UntilAsync(() => pending.Opacity > .98, "pending shown");
        Check(Find<TextBlock>("DetailTitle").Text == (narrow ? "上下文压缩" : "Context Compact"), "localized title");
        Check(pending.Text == (narrow ? "正在压缩上下文…" : "Context compacting…"), "localized hint");
        await response.FinishAsync("Compact summary.");
        await UntilAsync(() => pending.IsLoaded && pending.Opacity < .01 && Details.GetVisualDescendants()
            .OfType<MarkdownView>().Any(view => !view.IsStreaming && view.Source.Contains("Compact summary.")), "summary replaced the hint");
        await CloseDetailsAsync();
    }

    private async Task NewChatAsync()
    {
        var welcome = Find<Control>("Welcome");
        Click("NewChatButton");
        await UntilAsync(() => welcome.IsVisible && welcome.RenderTransform is ScaleTransform { ScaleX: > .6 and < 1 },
            "welcome scaling");
        await UntilAsync(() => welcome.Opacity == 1 && welcome.RenderTransform is ScaleTransform { ScaleX: 1 },
            "welcome settled");
        Check(Find<TextBlock>("ModelLabel").Text == Model, "built-in model label");
    }

    private async Task ToolAsync(bool timeline)
    {
        await using var response = await SendAsync();
        await response.PushAsync(new
        {
            tool_calls = new[] { new { index = 0, id = "sample", type = "function",
                function = new { name = "test_only", arguments = "{\"value\":" } } }
        });
        if (timeline)
        {
            await UntilAsync(() => Lookup<Button>("ToolDetail") != null, "inline tool preview");
            Click("ToolDetail");
        }
        else
        {
            await UntilAsync(() => Lookup<Button>("ThinkingGroup") != null, "tool preview");
            Click("ThinkingGroup");
            await UntilAsync(() => Lookup<Button>("DetailListItem") != null, "tool group opened");
            Click("DetailListItem");
        }
        var card = Find<Button>(timeline ? "ToolDetail" : "ThinkingGroup");
        int detachments = 0;
        card.DetachedFromVisualTree += (_, _) => detachments++;
        bool HasText(string value) => Details.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Any(text => text.Text?.Contains(value, StringComparison.Ordinal) == true);
        var panel = Find<StackPanel>("ToolDetailPanel");
        Check(HasText("value"), "partial arguments");
        await response.PushAsync(new { tool_calls = new[] { new { index = 0, function = new { arguments = "12345}" } } } });
        await UntilAsync(() => HasText("12345"), "tool arguments grew without reopening");
        Check(detachments == 0 && card == Find<Button>(timeline ? "ToolDetail" : "ThinkingGroup"),
            "provider argument delta keeps the pressed card mounted through row reconciliation");
        var argument = Details.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == "12345");
        // The visual may already contain text before its first layout and Loaded event.
        await UntilAsync(() => argument.IsLoaded && argument.Bounds.Width > 0, "tool argument ready for selection");
        argument.SelectionStart = 1;
        argument.SelectionEnd = 3;
        Check(argument.SelectedText == "23", "partial tool argument selected before result");
        // An unknown test tool exercises the registry's failure response without executing an action.
        await response.EndToolsAsync();
        await using var followUp = await provider.NextAsync().WaitAsync(Limit);
        await UntilAsync(() => Details.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text?.Contains("unavailable", StringComparison.OrdinalIgnoreCase) == true), "error shown in place");
        Check(panel.IsLoaded && argument.IsLoaded && argument.SelectedText == "23", "selection survives a tool result");
        await followUp.FinishAsync("The test tool was unavailable.");
        await CloseDetailsAsync();
    }

    private async Task IdleSpinnersAsync()
    {
        await UntilAsync(() => !window.GetVisualDescendants().OfType<WebCircularProgress>().Any(p => p.IsClockRunning) &&
            !window.GetVisualDescendants().OfType<GenerationDot>().Any(d => d.IsClockRunning),
            "no idle progress or generation dot clocks running");
        var cover = Find<WebConversationCover>("ConversationCover");
        var coverSpinner = cover.GetVisualDescendants().OfType<WebCircularProgress>().Single();
        Check(!cover.IsVisible && coverSpinner.IsPaused && !coverSpinner.IsClockRunning, "conversation cover spinner paused while idle");

        var probe = new Window { Width = 120, Height = 120, ShowInTaskbar = false, Opacity = 0 };
        var host = new Border { IsVisible = false };
        var spinner = new WebCircularProgress(24, 3, reduced: false);
        var dot = new GenerationDot(reducedMotion: false);
        host.Child = new StackPanel { Children = { spinner, dot } };
        probe.Content = host;
        probe.Show();
        try
        {
            await UntilAsync(() => TopLevel.GetTopLevel(spinner) is not null && TopLevel.GetTopLevel(dot) is not null, "probe controls attached");
            Check(!spinner.IsClockRunning, "spinner stays idle under hidden ancestor");
            Check(!dot.IsClockRunning, "generation dot stays idle under hidden ancestor");

            host.IsVisible = true;
            await UntilAsync(() => spinner.IsClockRunning && dot.IsClockRunning, "clocks start when ancestor becomes visible");

            spinner.IsVisible = false;
            Check(!spinner.IsClockRunning, "spinner stops when own IsVisible is false");
            spinner.IsVisible = true;
            Check(spinner.IsClockRunning, "spinner resumes when own IsVisible is true");

            spinner.IsPaused = true;
            Check(!spinner.IsClockRunning, "spinner stops when paused");
            spinner.IsPaused = false;
            Check(spinner.IsClockRunning, "spinner resumes when unpaused");

            host.IsVisible = false;
            Check(!spinner.IsClockRunning && !dot.IsClockRunning, "clocks stop when ancestor hides again");

            host.IsVisible = true;
            Check(spinner.IsClockRunning && dot.IsClockRunning, "clocks resume before detach");
            probe.Content = null;
            await UntilAsync(() => TopLevel.GetTopLevel(spinner) is null && TopLevel.GetTopLevel(dot) is null, "probe controls detached");
            Check(!spinner.IsClockRunning && !dot.IsClockRunning, "clocks stop on detach");
        }
        finally { probe.Close(); }
    }

    private async Task AttachmentDefaultsAsync(DesktopRuntime runtime)
    {
        Click("SettingsButton");
        await UntilAsync(() => Lookup<Button>("SettingsNavgeneration") is { IsEffectivelyVisible: true }, "Generation navigation");
        Click("SettingsNavgeneration");
        await UntilAsync(() => Lookup<Button>("AttachmentDelivery_image") is { IsEffectivelyVisible: true }, "Attachment defaults");
        foreach (var kind in new[] { "image", "video", "pdf", "file" })
            Check(Find<TextBlock>("AttachmentDelivery_" + kind + "Value").Text == "As File", kind + " defaults to file delivery");
        Click("AttachmentDelivery_image");
        await UntilAsync(() => Lookup<Button>("AttachmentDelivery_imageEmbed") is { IsEffectivelyVisible: true }, "Image delivery menu");
        Click("AttachmentDelivery_imageEmbed");
        await UntilAsync(() => Lookup<TextBlock>("AttachmentDelivery_imageValue") is { Text: "Embed Image" }, "Embed image applied");
        Check(!runtime.AttachmentAsFile("image") && runtime.AttachmentAsFile("video"), "delivery preferences are independent");
        Click("AttachmentDelivery_image");
        await UntilAsync(() => Lookup<Button>("AttachmentDelivery_imageFile") is { IsEffectivelyVisible: true }, "File delivery menu");
        Click("AttachmentDelivery_imageFile");
        await UntilAsync(() => Lookup<TextBlock>("AttachmentDelivery_imageValue") is { Text: "As File" }, "File delivery applied");
        Check(runtime.AttachmentAsFile("image"), "file delivery preference restored");
    }

    private async Task McpTransportAsync()
    {
        Click("SettingsNavmcp");
        await UntilAsync(() => Lookup<Button>("SettingsAddMcp") is { IsEffectivelyVisible: true }, "MCP navigation");
        Click("SettingsAddMcp");
        await UntilAsync(() => Lookup<Button>("McpTransportStdio") is { IsEffectivelyVisible: true }, "MCP editor");
        var tabs = Find<Button>("McpTransportStdio").GetVisualAncestors().OfType<DesktopPillTabs>().First();
        var detached = false;
        tabs.DetachedFromVisualTree += (_, _) => detached = true;
        Click("McpTransportStdio");
        Check(!detached && tabs.IsTransitioning && Find<TextBox>("McpCommand").IsEffectivelyEnabled &&
            !Find<TextBox>("McpUrl").IsEffectivelyEnabled, "Stdio keeps the active tab spring and disables network fields");
        await UntilAsync(() => !tabs.IsTransitioning, "Stdio settles");
        Click("McpTransportStreamable HTTP");
        Check(!detached && tabs.IsTransitioning && Find<TextBox>("McpUrl").IsEffectivelyEnabled &&
            !Find<TextBox>("McpCommand").IsEffectivelyEnabled, "return to HTTP animates without detaching");
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("SettingsAddMcp") is { IsEffectivelyVisible: true }, "exit unsaved MCP editor");
    }

    private async Task ModelInputStabilityAsync()
    {
        Click("SettingsNavmodels");
        const string name = "SettingsModelGroupautoOpenAI";
        await UntilAsync(() => Lookup<Button>(name) is { IsEffectivelyVisible: true }, "model list mounted");
        Click(name);
        MaterialCheckBox? Box() => window.GetVisualDescendants().OfType<MaterialCheckBox>()
            .FirstOrDefault(x => x.Classes.Contains("modelCheck") && x.IsEffectivelyVisible);
        await UntilAsync(() => Box() != null, "fetched model is visible");
        var check = Box()!;
        bool detached = false;
        check.DetachedFromVisualTree += (_, _) => detached = true;
        check.Focus();
        check.IsChecked = false;
        Check(!detached && check.IsFocused && Box() == check, "model off preserves input target and focus");
        Check(Find<TextBlock>(name + "Description").Text!.StartsWith("0 "), "provider count updated in place");
        check.IsChecked = true;
        Check(!detached && check.IsFocused && Box() == check, "model on preserves input target and focus");
        Click("SettingsAddCustomModel");
        await UntilAsync(() => Lookup<Button>("CustomModelProvider") != null, "provider selector visible");
        var trigger = Find<Button>("CustomModelProvider");
        trigger.Focus();
        Click("CustomModelProvider");
        var menu = await MenuAsync("provider menu mounted");
        var field = trigger.GetVisualAncestors().OfType<WebOutlinedField>().First();
        var outline = field.Children.OfType<Border>().First();
        await UntilAsync(() => menu.Surface.Opacity > .99 && outline.BorderThickness.Left == 2, "open provider keeps focus outline");
        Check(Avalonia.Media.RenderOptions.GetRequiresFullOpacityHandling(menu.Surface) == true, "menu ink and background use group opacity");
        menu.Close();
        await UntilAsync(() => !menu.IsAttachedToVisualTree(), "provider exit finishes");
        Check(trigger.IsFocused && outline.BorderThickness.Left == 2, "provider restores focus without losing outline");
        Click("CancelCustomModel");
        await UntilAsync(() => Lookup<Button>("CustomModelProvider") == null, "model editor closed");
    }

    private async Task AboutAsync()
    {
        await UntilAsync(() => Lookup<Button>("SettingsNavabout") is { IsEffectivelyVisible: true }, "About navigation");
        Click("SettingsNavabout");
        await UntilAsync(() => Lookup<Border>("AboutSponsor") is { Focusable: false }, "Sponsor has no button semantics");
        await UntilAsync(() => Lookup<Button>("AboutReleases") is { IsEffectivelyVisible: true }, "About update row");
        await UntilAsync(() => Lookup<TextBlock>("AboutUpdateLabel") is { Text: "Check for Updates" }, "About update label");
        await UntilAsync(() => Lookup<Border>("AboutRatingCard") is { IsEffectivelyVisible: true }, "About rating card");
        await UntilAsync(() => Lookup<Button>("RatingSubmit") is { IsEffectivelyEnabled: true }, "Rating submit");
        await UntilAsync(() => Lookup<TextBlock>("RatingCommentCount") is { Text: "0/10000" }, "Rating comment counter");
        Geometry? StarData(string star) =>
            Find<Button>(star).GetVisualDescendants().OfType<WebIcon>().FirstOrDefault()?.Data;
        var submit = Find<Button>("RatingSubmit");
        Check(submit.Transitions is not { Count: > 0 }, "Submit has only the rating color clock");
        var idleColor = (submit.Background as ISolidColorBrush)?.Color;
        Click("RatingStar5");
        await UntilAsync(() => (submit.Background as ISolidColorBrush)?.Color != idleColor, "Submit responds to rating");
        await UntilAsync(() => StarData("RatingStar5") != StarData("RatingStar4"), "Rating star selection");
    }
}
