using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

// The section owns its controls and transient validation state. The durable
// options stay with the backup scheduler, including after a folder picker returns.
internal sealed class BackupSettingsSection : StackPanel
{
    private readonly IBackupSettings settings;
    private readonly ArchiveActivity activity;
    private readonly ISettingsSurface surface;
    private readonly Page page;
    private readonly TextBlock error = new()
    {
        Name = "SettingsBackupError", FontSize = 14, LineHeight = 20, IsVisible = false, TextWrapping = TextWrapping.Wrap
    };
    private int revision;

    internal BackupSettingsSection(IBackupSettings settings, ArchiveActivity activity, ISettingsSurface surface, Page page)
    {
        this.settings = settings;
        this.activity = activity;
        this.surface = surface;
        this.page = page;
        Spacing = 24;
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        Render();
    }

    private bool Current(int version) =>
        version == revision && IsLoaded && surface.IsCurrent(page) && !activity.Busy;

    private bool Ready(int version) => Current(version) && !surface.DialogOpen;

    private void Render(string? focus = null)
    {
        int version = ++revision;
        var options = settings.ReadBackupOptions();
        async Task Toggle()
        {
            if (!Ready(version)) return;
            if (!options.Enabled && options.Directory == null) await ChooseFolderAsync(version, options);
            else Apply(version, options, options with { Enabled = !options.Enabled });
        }
        var enabled = Page.SwitchAsync("SettingsBackupEnabled", "Auto Backup",
            "Automatically export data on a schedule", RoundedIcons.Schedule, () => options.Enabled, Toggle);
        var rows = new List<Button> { enabled };
        if (options.Enabled)
        {
            Button? period = null;
            period = Page.Row("SettingsBackupPeriod", Get("Backup Frequency"), PeriodLabel(options.PeriodHours), RoundedIcons.Timer, () =>
            {
                if (!Ready(version)) return;
                surface.ShowMenu(period!, new[] { 24, 72, 120, 168, 720 }.Select(hours => new MaterialMenuItem("BackupPeriod" + hours,
                    PeriodLabel(hours), "", () => Apply(version, options, options with { PeriodHours = hours }),
                    Selected: hours == options.PeriodHours)));
            });
            rows.Add(period);
            var flags = Categories(options);
            rows.Add(Page.Row("SettingsBackupContent", Get("Backup Content"), flags.All(value => value)
                ? Get("Choose what to back up") : string.Join(", ", CategoryNames().Where((_, i) => flags[i])),
                RoundedIcons.Topic, async () => await ChooseCategoriesAsync(version, options)));
            rows.Add(Page.Row("SettingsBackupDirectory", Get("Backup Location"), options.Directory ?? Get("Select a folder"),
                RoundedIcons.Folder, async () => await ChooseFolderAsync(version, options)));
            rows.Add(Page.Switch("SettingsBackupDeleteOld", "Delete Old Backups",
                "Keep the newest automatic backups. Delete extra copies after a complete backup.", RoundedIcons.Delete,
                () => options.DeleteOldBackups, () => Apply(version, options, options with { DeleteOldBackups = !options.DeleteOldBackups })));
            if (options.DeleteOldBackups) rows.Add(CountRow(version, options));
        }
        Children.Clear();
        Children.Add(Page.Group("Auto Backup", rows.ToArray()));
        Children.Add(error);
        if (focus != null) this.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focus)?.Focus();
    }

    private static string PeriodLabel(int hours) => Get(hours switch
    {
        24 => "1 day", 72 => "3 days", 120 => "5 days", 168 => "1 week", 720 => "1 month",
        _ => UiText.Format("%1$d hours", hours)
    });

    private Button CountRow(int version, DesktopBackupOptions options)
    {
        void Save(int value)
        {
            if (value != options.MaxCount) Apply(version, options, options with { MaxCount = value });
        }
        async Task Custom()
        {
            if (!Ready(version)) return;
            var dialog = new BackupRetentionDialog(options.MaxCount, surface.ReducedMotion,
                value => Commit(version, options, options with { MaxCount = value }));
            await surface.ShowAsync(dialog, dialog.Input);
            RefreshAfterDialog(version, options, "SettingsBackupCount");
        }
        Button? row = null;
        row = Page.Row("SettingsBackupCount", Get("Maximum Backups to Keep"),
            options.MaxCount.ToString(CultureInfo.InvariantCulture), RoundedIcons.History, () =>
            {
                if (Ready(version)) surface.ShowMenu(row!, BackupRetentionDialog.Choices(options.MaxCount, Save, Custom));
            });
        return row;
    }

    private void Apply(int version, DesktopBackupOptions expected, DesktopBackupOptions next, string? focus = null)
    {
        if (!Ready(version)) return;
        try
        {
            focus ??= (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control)?.Name;
            if (!settings.TryConfigureBackup(expected, next))
            {
                Render(focus);
                throw new InvalidOperationException(Get("Failed to submit. Please try again."));
            }
            error.IsVisible = false;
            Render(focus);
        }
        catch (Exception failure) { ShowError(failure); }
    }

    // Save explicit decisions in the click handler. A window may exit while
    // the dialog is fading, so only focus and rendering wait for completion.
    private void Commit(int version, DesktopBackupOptions expected, DesktopBackupOptions next)
    {
        if (!Current(version) || expected != next && !settings.TryConfigureBackup(expected, next))
            throw new InvalidOperationException(Get("Failed to submit. Please try again."));
        error.IsVisible = false;
    }

    private void RefreshAfterDialog(int version, DesktopBackupOptions expected, string focus)
    {
        if (!Ready(version)) return;
        try { if (settings.ReadBackupOptions() != expected) Render(focus); }
        catch (Exception failure) { ShowError(failure); }
    }

    private void ShowError(Exception failure)
    {
        error.Text = failure.Message;
        error.IsVisible = true;
    }

    private async Task ChooseFolderAsync(int version, DesktopBackupOptions options)
    {
        if (!Ready(version) || TopLevel.GetTopLevel(this) is not { } owner) return;
        error.IsVisible = false;
        try
        {
            string directory;
            using (var picker = activity.TryPick())
            {
                if (picker == null) return;
                var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    { Title = Get("Backup Location"), AllowMultiple = false });
                if (folders.Count == 0) return;
                using var folder = folders[0];
                directory = folder.TryGetLocalPath() ?? throw new NotSupportedException(Get("Select a local backup directory."));
            }
            Apply(version, options, options with { Directory = directory, Enabled = true }, "SettingsBackupEnabled");
        }
        catch (Exception failure) { if (Current(version)) ShowError(failure); }
        finally
        {
            if (Current(version)) this.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(control => control.Name == "SettingsBackupEnabled")?.Focus();
        }
    }

    private static string[] CategoryNames() => [Get("Conversations"), Get("Memories and Skills"), Get("System Prompts"), Get("Settings")];

    private static bool[] Categories(DesktopBackupOptions options)
    {
        var selected = options.Categories ?? new(true, true, true, true);
        return [selected.Conversations, selected.Memories, selected.SystemPrompts, selected.Settings];
    }

    private async Task ChooseCategoriesAsync(int version, DesktopBackupOptions options)
    {
        if (!Ready(version)) return;
        var dialog = new MaterialPageDialog(Get("Choose Backup Content"), surface.ReducedMotion);
        bool[] values = Categories(options);
        var choices = CategoryNames().Select((name, index) => new MaterialCheckBox
        {
            Name = "BackupCategory" + index, Content = name, IsChecked = values[index], HorizontalAlignment = HorizontalAlignment.Stretch
        }).ToArray();
        var cancel = MaterialControls.DialogAction("Cancel", "CancelBackupContent");
        var accept = MaterialControls.DialogAction("OK", "AcceptBackupContent");
        foreach (var choice in choices)
        {
            dialog.Section.Children.Add(choice);
            choice.IsCheckedChanged += (_, _) => accept.IsEnabled = choices.Any(item => item.IsChecked == true);
        }
        bool Selected(int index) => choices[index].IsChecked == true;
        var problem = new TextBlock { Name = "BackupContentError", IsVisible = false, TextWrapping = TextWrapping.Wrap };
        problem.Bind(TextBlock.ForegroundProperty, problem.GetResourceObservable("Error"));
        dialog.Section.Children.Add(problem);
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) =>
        {
            if (!accept.IsEnabled || !accept.IsLoaded || !dialog.Section.IsHitTestVisible) return;
            try
            {
                Commit(version, options, options with { Categories = new(Selected(0), Selected(1), Selected(2), Selected(3)) });
                dialog.Dismiss("apply");
            }
            catch (Exception failure)
            {
                problem.Text = failure.Message;
                problem.IsVisible = true;
            }
        };
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, dialog);
        RefreshAfterDialog(version, options, "SettingsBackupContent");
    }
}
