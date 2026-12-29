using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    public static async Task CheckBackupRetentionAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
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
            try { await new WindowTests(host, provider).ExerciseRetentionAsync(runtime, narrow); }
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
        input.Text = narrow ? "\uff11\uff18" : "\u0661\u0668";
        Click("SaveBackupCount");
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
