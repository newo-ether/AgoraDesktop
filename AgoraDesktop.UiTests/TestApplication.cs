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
        // These groups do not start Avalonia, a host, or a production activation channel.
        bool contextOnly = Environment.GetCommandLineArgs().Contains("--context-presentation");
        if (contextOnly || Environment.GetCommandLineArgs().Length == 1)
        {
            ContextPresentationTests.RunAsync().GetAwaiter().GetResult();
            if (contextOnly) return 0;
        }
        bool instanceOnly = Environment.GetCommandLineArgs().Contains("--instance-lifetime");
        if (instanceOnly || Environment.GetCommandLineArgs().Length == 1)
        {
            InstanceLifetimeTests.RunAsync().GetAwaiter().GetResult();
            if (instanceOnly) return 0;
        }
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
                bool captionOnly = Environment.GetCommandLineArgs().Contains("--linux-caption");
                if (captionOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await LinuxCaptionTests.RunAsync();
                    if (captionOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (Environment.GetCommandLineArgs().Contains("--voice-drawer"))
                {
                    await WindowTests.RunAsync(desktop, 1280, voiceDrawerOnly: true);
                    await WindowTests.RunAsync(desktop, 480, voiceDrawerOnly: true);
                    desktop.Shutdown(0);
                    return;
                }
                bool geometryOnly = Environment.GetCommandLineArgs().Contains("--message-geometry");
                if (geometryOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await MessageGeometryTests.RunAsync(desktop);
                    if (geometryOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (Environment.GetCommandLineArgs().Contains("--markdown-long-traces"))
                {
                    await MarkdownLongTraceTests.RunAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--thinking-switch"))
                {
                    await ThinkingSwitchTests.CheckThinkingSwitchAsync(desktop, 1280);
                    await ThinkingSwitchTests.CheckThinkingSwitchAsync(desktop, 480);
                    desktop.Shutdown(0);
                    return;
                }
                bool backupOnly = Environment.GetCommandLineArgs().Contains("--backup-retention");
                if (backupOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await BackupRetentionTests.CheckBackupRetentionAsync(desktop, 1280);
                    await BackupRetentionTests.CheckBackupRetentionAsync(desktop, 480);
                    if (backupOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool branchOnly = Environment.GetCommandLineArgs().Contains("--branch-admission");
                if (branchOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await BranchAdmissionTests.CheckBranchAdmissionAsync(desktop);
                    if (branchOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool waitsOnly = Environment.GetCommandLineArgs().Contains("--provider-waits");
                if (waitsOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await ProviderWaitTests.CheckProviderWaitsAsync(desktop);
                    if (waitsOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool modelContextOnly = Environment.GetCommandLineArgs().Contains("--model-context");
                if (modelContextOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await ChatModelSelectionTests.VerifyOverlappingRequests();
                    await ModelContextTests.CheckModelContextAsync(desktop, 1280);
                    await ModelContextTests.CheckModelContextAsync(desktop, 480);
                    if (modelContextOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool pickersOnly = Environment.GetCommandLineArgs().Contains("--task-pickers");
                if (pickersOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await TaskPickerTests.CheckTaskPickersAsync(desktop, 1280);
                    await TaskPickerTests.CheckTaskPickersAsync(desktop, 480);
                    if (pickersOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                await ReadingControlsTests.CheckReadingControlsAsync();
                if (Environment.GetCommandLineArgs().Contains("--inline-preview"))
                {
                    await HtmlPreviewTests.CheckHtmlPreviewAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--reading-controls"))
                {
                    await VoiceVisionTests.CheckVisionAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--markdown-media"))
                {
                    await MarkdownMediaTests.CheckMarkdownMediaAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--markdown-parity"))
                {
                    await SelectionFillTests.CheckSelectionFillAsync();
                    await FormulaAndScrollTests.CheckFormulaAndScrollAsync();
                    await SelectionScrollTests.CheckMarkdownEdgesAsync();
                    await MarkdownParityTests.CheckMarkdownParityAsync();
                    await MarkdownMediaTests.CheckMarkdownMediaAsync();
                    desktop.Shutdown(0);
                    return;
                }
                if (Environment.GetCommandLineArgs().Contains("--chat-history"))
                {
                    await MessageVirtualizationTests.CheckMessageVirtualizationAsync(desktop);
                    desktop.Shutdown(0);
                    return;
                }
                bool languagesOnly = Environment.GetCommandLineArgs().Contains("--languages");
                if (languagesOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await LanguageTests.CheckLanguagesAsync(desktop);
                    if (languagesOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                bool remoteOnly = Environment.GetCommandLineArgs().Contains("--remote-settings");
                if (Environment.GetCommandLineArgs().Contains("--settings-workflows"))
                {
                    await WindowTests.RunAsync(desktop, 1280, settingsOnly: true);
                    desktop.Shutdown(0);
                    return;
                }
                bool alertsOnly = Environment.GetCommandLineArgs().Contains("--notifications");
                if (Environment.GetCommandLineArgs().Contains("--settings-sizes"))
                {
                    foreach (var width in new[] { 800, 839, 840, 960, 961, 1600 })
                    {
                        await NotificationTests.CheckNotificationsAsync(desktop, width);
                        await RemoteSettingsTests.CheckRemoteSettingsAsync(desktop, width);
                    }
                    desktop.Shutdown(0);
                    return;
                }
                if (alertsOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    await NotificationTests.CheckNotificationsAsync(desktop, 480);
                    await NotificationTests.CheckNotificationsAsync(desktop, 1280);
                    if (alertsOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (remoteOnly || Environment.GetCommandLineArgs().Length == 1)
                {
                    RemoteSettingsTests.CheckFiloCodes();
                    // Finish in English before the existing English catalog and geometry checks.
                    await RemoteSettingsTests.CheckRemoteSettingsAsync(desktop, 480);
                    await RemoteSettingsTests.CheckRemoteSettingsAsync(desktop, 1280);
                    if (remoteOnly)
                    {
                        desktop.Shutdown(0);
                        return;
                    }
                }
                if (Environment.GetCommandLineArgs().Contains("--peer-list"))
                {
                    await PeerListTests.RunPeerListAsync(desktop, 1280);
                    await PeerListTests.RunPeerListAsync(desktop, 480);
                    desktop.Shutdown(0);
                    return;
                }
                await StatisticsTests.CheckStatisticsAsync();
                if (Environment.GetCommandLineArgs().Contains("--statistics"))
                {
                    desktop.Shutdown(0);
                    return;
                }
                CheckVariableFont();
                await SelectionFillTests.CheckSelectionFillAsync();
                await MenuKeepOpenTests.CheckSyncMenuKeepOpenAsync();
                await FormulaAndScrollTests.CheckFormulaAndScrollAsync();
                await SelectionScrollTests.CheckMarkdownEdgesAsync();
                await MarkdownParityTests.CheckMarkdownParityAsync();
                await CrossfadeTests.CheckCrossfadeAsync();
                await VoiceSpectrumTests.CheckVoiceSpectrumAsync();
                await VoiceVisionTests.CheckVisionAsync();
                await HtmlPreviewTests.CheckHtmlPreviewAsync();
                await HtmlImageTests.CheckPreviewImagesAsync();
                await MarkdownMediaTests.CheckMarkdownMediaAsync();
                await ThinkingSwitchTests.CheckThinkingSwitchAsync(desktop, 1280);
                await ThinkingSwitchTests.CheckThinkingSwitchAsync(desktop, 480);
                await WindowTests.RunAsync(desktop, 1280);
                await WindowTests.RunAsync(desktop, 480);
                await PeerListTests.RunPeerListAsync(desktop, 1280);
                await PeerListTests.RunPeerListAsync(desktop, 480);
                await MessageVirtualizationTests.CheckMessageVirtualizationAsync(desktop);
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
