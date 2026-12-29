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
    private readonly Func<DesktopBackupOptions> read;
    private readonly Action<DesktopBackupOptions> configure;
    private readonly ArchiveActivity activity;
    private readonly Func<bool> currentPage;
    private readonly Action<Control, IEnumerable<WebMenuItem>> menu;
    private readonly Func<WebPageDialog, Control, Task<string?>> show;
    private readonly bool reduced;
    private readonly TextBlock error = new()
    {
        Name = "SettingsBackupError", FontSize = 14, LineHeight = 20, IsVisible = false, TextWrapping = TextWrapping.Wrap
    };
    private int revision;

    internal BackupSettingsSection(Func<DesktopBackupOptions> read, Action<DesktopBackupOptions> configure,
        ArchiveActivity activity, Func<bool> currentPage, Action<Control, IEnumerable<WebMenuItem>> menu,
        Func<WebPageDialog, Control, Task<string?>> show, bool reduced)
    {
        this.read = read;
        this.configure = configure;
        this.activity = activity;
        this.currentPage = currentPage;
        this.menu = menu;
        this.show = show;
        this.reduced = reduced;
        Spacing = 24;
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        Render();
    }

    private bool Current(int version) => version == revision && IsLoaded && currentPage() && !activity.Busy;

    private void Render(string? focus = null)
    {
        int version = ++revision;
        var options = read();
        async Task Toggle()
        {
            if (!Current(version)) return;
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
                if (!Current(version)) return;
                menu(period!, new[] { 24, 72, 120, 168, 720 }.Select(hours => new WebMenuItem("BackupPeriod" + hours,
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
            if (!Current(version)) return;
            var dialog = new BackupRetentionDialog(options.MaxCount, reduced);
            if (await show(dialog, dialog.Input) == "save" && dialog.ConfirmedCount is { } value) Save(value);
        }
        Button? row = null;
        row = Page.Row("SettingsBackupCount", Get("Maximum Backups to Keep"),
            options.MaxCount.ToString(CultureInfo.InvariantCulture), RoundedIcons.History, () =>
            {
                if (Current(version)) menu(row!, BackupRetentionDialog.Choices(options.MaxCount, Save, Custom));
            });
        return row;
    }

    private void Apply(int version, DesktopBackupOptions expected, DesktopBackupOptions next, string? focus = null)
    {
        if (!Current(version)) return;
        try
        {
            focus ??= (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control)?.Name;
            if (read() == expected) configure(next);
            error.IsVisible = false;
            Render(focus);
        }
        catch (Exception failure) { ShowError(failure); }
    }

    private void ShowError(Exception failure)
    {
        error.Text = failure.Message;
        error.IsVisible = true;
    }

    private async Task ChooseFolderAsync(int version, DesktopBackupOptions options)
    {
        if (!Current(version) || TopLevel.GetTopLevel(this) is not { } owner) return;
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
        if (!Current(version)) return;
        var dialog = new WebPageDialog(Get("Choose Backup Content"), reduced);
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
        NativeExportSelection? confirmed = null;
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) =>
        {
            if (!accept.IsEnabled || confirmed != null) return;
            confirmed = new(Selected(0), Selected(1), Selected(2), Selected(3));
            dialog.Dismiss("apply");
        };
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        if (await show(dialog, dialog) == "apply" && confirmed != null)
            Apply(version, options, options with { Categories = confirmed });
    }
}
