using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class BackupRetentionTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    public static async Task CheckBackupRetentionAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        if (width == 1280) await SettingsWorkflowTests.CheckArchiveActivityAsync();
        var directory = Directory.CreateTempSubdirectory("Agora-BackupRetention-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            bool narrow = width == 480;
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = narrow ? "zh" : "en";
                root["reduceMotion"] = narrow;
                root["desktopAutoUpdateCheck"] = false;
                // Keep the automatic writer from updating the backup timestamp
                // while this test checks that Cancel causes no settings writes.
                root["lastDesktopBackupTimestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            });
            runtime.ConfigureBackup(new(Directory: directory.CreateSubdirectory("copies").FullName,
                MaxCount: narrow ? 2 : 11));
            var host = new MainWindow(runtime)
            {
                Width = width, MinWidth = width, Height = 760, ShowInTaskbar = false, ShowActivated = false
            };
            desktop.MainWindow = host;
            host.Show();
            try { await new BackupRetentionTests(host, provider).ExerciseRetentionAsync(runtime, narrow); }
            finally { host.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task ExerciseRetentionAsync(DesktopRuntime runtime, bool narrow)
    {
        await UntilAsync(() => Lookup<Button>("SettingsButton") is { IsLoaded: true }, "settings button ready");
        Click("SettingsButton");
        var nav = narrow ? "SettingsHomedata" : "SettingsNavdata";
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "data settings available");
        Click(nav);
        await UntilAsync(() => Lookup<ToggleButton>("SettingsBackupEnabled") is { IsLoaded: true }, "auto backup visible");
        Check(Lookup<Button>("SettingsBackupDeleteOld") == null, "retention hidden for disabled backups");
        Click("SettingsBackupEnabled");
        await UntilAsync(() => Lookup<ToggleButton>("SettingsBackupDeleteOld") is { IsLoaded: true, IsChecked: false },
            "retention is opt-in");
        Check(Lookup<Button>("SettingsBackupCount") == null, "count hidden before opting in");
        Click("SettingsBackupDeleteOld");
        var initial = runtime.ReadBackupOptions();
        await Count(narrow ? 2 : 11);
        var before = runtime.Settings.Read().Json;
        var input = await Custom();
        Check(input.Text == initial.MaxCount.ToString() && input.SelectedText == input.Text, "custom input selects the current count");
        foreach (string invalid in new[] { "", "0", "-1", "1.5", "2147483648", "abc" })
        {
            input.Text = invalid;
            Check(!Find<Button>("SaveBackupCount").IsEnabled && Find<TextBlock>("BackupCountError").IsVisible,
                "invalid count rejected " + invalid);
        }
        input.Text = "18";
        Click("CancelBackupCount");
        await UntilAsync(() => Lookup<TextBox>("BackupCountInput") == null, "cancel closes the custom dialog");
        Check(runtime.Settings.Read().Json == before, "cancel leaves settings untouched");
        input = await Custom();
        input.Text = int.MaxValue.ToString();
        Check(Find<Button>("SaveBackupCount").IsEnabled, "the largest positive 32-bit integer is accepted");
        input.Text = narrow ? "\uff11\uff18" : "\u0661\u0668";
        var attributes = File.GetAttributes(runtime.Paths.Settings);
        try
        {
            File.SetAttributes(runtime.Paths.Settings, attributes | FileAttributes.ReadOnly);
            Click("SaveBackupCount");
            Check(input.IsLoaded && Find<TextBlock>("BackupCountError").IsVisible && runtime.Settings.Read().Json == before,
                "A failed custom count save retains the same draft without changing backup options");
        }
        finally { File.SetAttributes(runtime.Paths.Settings, attributes); }
        Click("SaveBackupCount");
        Check(runtime.ReadBackupOptions().MaxCount == 18, "count confirmation commits before dialog dismissal");
        await Count(18);
        Click("SettingsBackupCount");
        await UntilAsync(() => Lookup<Button>("BackupCount2") is { IsLoaded: true }, "presets available");
        Click("BackupCount2");
        await Count(2);
        Click("SettingsBackupDeleteOld");
        await UntilAsync(() => Lookup<Button>("SettingsBackupCount") == null, "retention disabled");
        Check(runtime.ReadBackupOptions() == (initial with { MaxCount = 2, DeleteOldBackups = false }),
            "disabling deletion preserves the limit and all other backup options");
        Click("SettingsBackupDeleteOld");
        await Count(2);
        var stale = Find<ToggleButton>("SettingsBackupDeleteOld");
        var retained = runtime.ReadBackupOptions();
        Click("SettingsBackupContent");
        await UntilAsync(() => Lookup<CheckBox>("BackupCategory3") is { IsLoaded: true }, "category editor available");
        for (int i = 0; i < 4; i++) Find<CheckBox>("BackupCategory" + i).IsChecked = false;
        Check(!Find<Button>("AcceptBackupContent").IsEnabled, "at least one backup category is required");
        Click("CancelBackupContent");
        await UntilAsync(() => Lookup<Button>("CancelBackupContent") == null, "category picker closes");
        Check(runtime.ReadBackupOptions() == retained, "cancelling category edits retains the previous choices");
        Click("SettingsBackupContent");
        await UntilAsync(() => Lookup<CheckBox>("BackupCategory3") is { IsLoaded: true }, "category editor reopens");
        Find<CheckBox>("BackupCategory3").IsChecked = false;
        Click("AcceptBackupContent");
        Check(runtime.ReadBackupOptions().Categories is { Settings: false }, "category confirmation commits before dialog dismissal");
        await UntilAsync(() => Lookup<Button>("AcceptBackupContent") == null, "category picker closed after saving");
        stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(runtime.ReadBackupOptions() == (retained with { Categories = new(true, true, true, false) }),
            "a detached switch cannot change the new backup section");
        input = await Custom();
        input.Text = "21";
        var revoked = runtime.ReadBackupOptions() with { DeleteOldBackups = false };
        runtime.ConfigureBackup(revoked);
        Click("SaveBackupCount");
        Check(input.IsLoaded && input.Text == "21" && Find<TextBlock>("BackupCountError").IsVisible &&
            runtime.ReadBackupOptions() == revoked, "an open count editor cannot restore revoked cleanup");
        Click("CancelBackupCount");
        await UntilAsync(() => Lookup<TextBox>("BackupCountInput") == null && Lookup<Button>("SettingsBackupCount") == null,
            "closing a stale editor reloads the current cleanup preference");

        Task Count(int expected) => UntilAsync(() =>
            Lookup<Button>("SettingsBackupCount") is { IsLoaded: true } &&
            Lookup<TextBlock>("SettingsBackupCountDescription")?.Text == expected.ToString() &&
            runtime.ReadBackupOptions().MaxCount == expected, "stored and displayed count " + expected);

        async Task<TextBox> Custom()
        {
            Find<Button>("SettingsBackupCount").BringIntoView();
            Click("SettingsBackupCount");
            await UntilAsync(() => Lookup<Button>("BackupCountCustom") is { IsLoaded: true }, "custom option visible");
            Check(new[] { 1, 2, 3, 7, 14, 30 }.All(n => Lookup<Button>("BackupCount" + n) != null), "all six retention presets");
            Click("BackupCountCustom");
            await UntilAsync(() => Lookup<TextBox>("BackupCountInput") is { IsFocused: true }, "count editor focused");
            return Find<TextBox>("BackupCountInput");
        }
    }
}
