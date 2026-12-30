using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal interface IArchiveHost : ISettingsSurface
{
    Task ImportedAsync(bool resetSelection, bool applyAppearance);
    void ShowStorage(DesktopSettingsPage page);
    void ReturnToData();
    Task DeleteAsync(StoredConversation chat);
    Task ReloadAsync();
}

internal sealed class ArchiveTransfer(IArchiveTransfer transfer, ArchiveActivity activity, IArchiveHost host,
    string root, IStorageProvider storage)
{
    private bool CanPick(DesktopSettingsPage page) => host.IsCurrent(page) && !host.DialogOpen;

    internal Task<string?> ShowArchiveDialogAsync(MaterialPageDialog dialog, Control focus) =>
        activity.ShowAsync(dialog, () => host.ShowAsync(dialog, focus));

    public async Task ImportArchivePickerAsync(DesktopSettingsPage page)
    {
        using var picker = CanPick(page) ? activity.TryPick() : null;
        if (picker == null) return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = UiText.Get("Import") + " .agora", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType(UiText.Get("Agora archive")) { Patterns = ["*.agora"] }] });
            if (files.Count == 0) return;
            using var file = files[0];
            if (host.Closing) return;
            string path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a downloaded local archive."));
            await activity.RunAsync(() => ImportArchiveAsync(path), picker);
        }
        catch (Exception error) { if (!host.Closing) host.Notice(UiText.Detail(UiText.Get("Import failed"), error.Message)); }
    }

    internal Task ImportArchiveDialogAsync(string path) =>
        activity.RunAsync(() => ImportArchiveAsync(path));

    private async Task ImportArchiveAsync(string path)
    {
        NativeArchive? archive = null;
        NativeArchivePreview? preview = null;
        try
        {
            await ArchiveProgressAsync(UiText.Get("Loading…"), async () =>
            {
                await Task.Run(() => { archive = new NativeArchive(path); preview = transfer.PreviewArchive(archive); });
            });
        }
        catch { archive?.Dispose(); throw; }
        using (archive)
        {
            if (archive is null || preview is null || host.Closing) return;
            var dialog = new MaterialPageDialog(UiText.Get("Import") + " .agora", host.ReducedMotion);
            dialog.Section.Children.Add(ArchiveText(Path.GetFileName(path)));
            if (archive.Categories.Contains("conversations"))
                dialog.Section.Children.Add(ArchiveText(string.Join("\n",
            UiText.Detail(UiText.Get("Conversations"), preview.Conversations),
            UiText.Detail(UiText.Get("Messages"), preview.Messages),
            UiText.Detail(UiText.Get("Tasks"), preview.Tasks))));
            if (archive.Categories.Contains("memories")) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Memories and Skills"), preview.Memories)));
            if (archive.Categories.Contains("system_prompts")) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("System Prompts"), preview.SystemPrompts)));
            if (archive.Categories.Contains("settings")) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Settings"), preview.Settings)));
            foreach (var category in archive.Categories.Where(category => category is not ("conversations" or "memories" or "system_prompts" or "settings")))
                dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Skipped category"), category)));
            var decisions = new Dictionary<string, Func<NativeImportStrategy>>(StringComparer.Ordinal);
            foreach (var (category, label, prefix) in new[] { ("conversations", UiText.Get("Conversations"), "Archive"),
                ("memories", UiText.Get("Memories and Skills"), "ArchiveMemories"), ("system_prompts", UiText.Get("System Prompts"), "ArchivePrompts"),
                ("settings", UiText.Get("Settings"), "ArchiveSettings") })
            {
                if (!archive.Categories.Contains(category)) continue;
                decisions.Add(category, AddArchiveStrategy(dialog, label, prefix,
                    category == "conversations" ? UiText.Get("Replace deletes all existing conversations. Imported Tasks and Loops stay disabled.")
                    : category == "memories" ? UiText.Get("Replace deletes existing Memories, Skills, and Active Memory.")
                    : category == "settings" ? UiText.Get("Replace resets portable settings only. Imported tools and connections are not enabled.") : UiText.Get("Replace removes existing System Prompts.")));
            }
            NativeImportStrategy Strategy(string category) => decisions.TryGetValue(category, out var read) ? read() : NativeImportStrategy.Skip;
            var cancel = MaterialControls.DialogAction("Cancel", "CancelArchiveImport");
            var import = MaterialControls.DialogAction("Import", "ConfirmArchiveImport");
            import.IsEnabled = decisions.Count > 0;
            NativeImportSelection? selection = null;
            cancel.Click += (_, _) => dialog.Dismiss();
            import.Click += (_, _) =>
            {
                selection ??= new(Strategy("conversations"), Strategy("memories"), Strategy("system_prompts"), Strategy("settings"));
                dialog.Dismiss("import");
            };
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(import); dialog.Section.Children.Add(dialog.Footer);
            string? choice = await ShowArchiveDialogAsync(dialog, dialog);
            if (choice != "import" || selection == null) return;
            NativeArchiveResult? result = null;
            await ArchiveProgressAsync(UiText.Get("Importing…"), async () => result = await transfer.ImportArchiveAsync(archive, selection));
            if (host.Closing) return;
            await host.ImportedAsync(selection.Conversations != NativeImportStrategy.Skip, true);
            await ArchiveResultAsync(result!.Warnings.Any(warning => warning.StartsWith("Memories category failed:", StringComparison.Ordinal))
                ? UiText.Get("Import incomplete") : UiText.Get("Import complete"), result);
        }
    }

    private Func<NativeImportStrategy> AddArchiveStrategy(MaterialPageDialog dialog, string label, string prefix, string warningText)
    {
        var strategies = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 16, 0, 0) };
        var heading = ArchiveText(label); heading.Margin = default; strategies.Children.Add(heading);
        string group = prefix == "Archive" ? "archive-strategy" : prefix + "-strategy";
        var skip = new MaterialRadioButton { Name = prefix + "Skip", Content = UiText.Get("Skip"), GroupName = group, HorizontalAlignment = HorizontalAlignment.Stretch };
        var merge = new MaterialRadioButton { Name = prefix + "Merge", Content = UiText.Get("Merge"), GroupName = group, IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var replace = new MaterialRadioButton { Name = prefix + "Replace", Content = UiText.Get("Replace"), GroupName = group, HorizontalAlignment = HorizontalAlignment.Stretch };
        strategies.Children.Add(skip); strategies.Children.Add(merge); strategies.Children.Add(replace); dialog.Section.Children.Add(strategies);
        var warning = ArchiveText(warningText); warning.IsVisible = false;
        warning.Bind(TextBlock.ForegroundProperty, warning.GetResourceObservable("Error"));
        replace.IsCheckedChanged += (_, _) => warning.IsVisible = replace.IsChecked == true;
        dialog.Section.Children.Add(warning);
        return () => skip.IsChecked == true ? NativeImportStrategy.Skip : replace.IsChecked == true ? NativeImportStrategy.Replace : NativeImportStrategy.Merge;
    }

    public async Task PickExternalHistoryAsync(DesktopSettingsPage page, bool claude)
    {
        using var picker = CanPick(page) ? activity.TryPick() : null;
        if (picker == null) return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Get(claude ? "Import from Claude" : "Import from ChatGPT"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ZIP / JSON") { Patterns = ["*.zip", "*.json"] }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            if (host.Closing) return;
            var path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a downloaded local archive."));
            await activity.RunAsync(() => ImportExternalHistoryAsync(path, claude), picker);
        }
        catch (Exception error) { if (!host.Closing) host.Notice(Get("Import failed") + " · " + Get(error.Message)); }
    }

    private async Task ImportExternalHistoryAsync(string path, bool claude)
    {
        ExternalHistory? history = null;
        try
        {
            await ArchiveProgressAsync(Get("Loading…"), async () =>
                history = await Task.Run(() => ExternalHistory.PrepareAsync(path, claude, Path.Combine(root, "archive-work"))));
            if (history is null || host.Closing) return;
            var preview = new MaterialPageDialog(Get("Import Preview"), host.ReducedMotion);
            preview.Section.Children.Add(ArchiveText(Path.GetFileName(path)));
            preview.Section.Children.Add(ArchiveText(Get("Conversations") + "   " + history.Conversations));
            preview.Section.Children.Add(ArchiveText(Get("Messages") + "   " + history.Messages));
            if (history.Skipped > 0)
                preview.Section.Children.Add(ArchiveText(Get("Skipped items or unsupported attachments") + "   " + history.Skipped));
            var cancel = MaterialControls.DialogAction(Get("Cancel"), "CancelHistoryImport");
            var import = MaterialControls.DialogAction(Get("Import"), "ConfirmHistoryImport");
            cancel.Click += (_, _) => preview.Dismiss();
            import.Click += (_, _) => preview.Dismiss("import");
            preview.Footer.Children.Add(cancel); preview.Footer.Children.Add(import);
            preview.Section.Children.Add(preview.Footer);
            if (await ShowArchiveDialogAsync(preview, preview) != "import") return;
            NativeArchiveResult? result = null;
            await ArchiveProgressAsync(Get("Importing…"), async () =>
            {
                using var archive = await Task.Run(() => new NativeArchive(history.Path));
                result = await transfer.ImportArchiveAsync(archive, new NativeImportSelection());
            });
            if (host.Closing) return;
            await host.ImportedAsync(false, false);
            await ArchiveResultAsync(Get("Import Successful"), result!);
        }
        finally
        {
            try { history?.Dispose(); }
            catch (IOException error) { if (!host.Closing) host.Notice(error.Message); }
        }
    }

    public async Task ExportArchivePickerAsync(DesktopSettingsPage page)
    {
        using var picker = CanPick(page) ? activity.TryPick() : null;
        if (picker == null) return;
        try
        {
            var selection = await ExportArchiveCategoriesAsync();
            if (selection is null || host.Closing) return;
            using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("Export") + " .agora", SuggestedFileName = "Agora_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".agora", DefaultExtension = "agora",
                FileTypeChoices = [new FilePickerFileType(UiText.Get("Agora archive")) { Patterns = ["*.agora"] }]
            });
            if (file is null || host.Closing) return;
            string path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a local destination."));
            await activity.RunAsync(async () =>
            {
                NativeArchiveResult? result = null;
                await ArchiveProgressAsync(UiText.Get("Exporting…"), async () => result = await transfer.ExportArchiveAsync(path, selection));
                await ArchiveResultAsync(UiText.Get("Export complete"), result!);
            }, picker);
        }
        catch (Exception error) { if (!host.Closing) host.Notice(UiText.Detail(UiText.Get("Export failed"), error.Message)); }
    }

    private async Task<NativeExportSelection?> ExportArchiveCategoriesAsync()
    {
        var dialog = new MaterialPageDialog(UiText.Get("Export") + " .agora", host.ReducedMotion);
        var conversations = new MaterialCheckBox { Name = "ExportConversations", Content = UiText.Get("Conversations"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var memories = new MaterialCheckBox { Name = "ExportMemories", Content = UiText.Get("Memories and Skills"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var prompts = new MaterialCheckBox { Name = "ExportPrompts", Content = UiText.Get("System Prompts"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var settings = new MaterialCheckBox { Name = "ExportSettings", Content = UiText.Get("Settings"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        dialog.Section.Children.Add(conversations); dialog.Section.Children.Add(memories); dialog.Section.Children.Add(prompts); dialog.Section.Children.Add(settings);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelArchiveExport"); var next = MaterialControls.DialogAction("Export", "ConfirmArchiveExport");
        void Update() => next.IsEnabled = conversations.IsChecked == true || memories.IsChecked == true || prompts.IsChecked == true || settings.IsChecked == true;
        conversations.IsCheckedChanged += (_, _) => Update(); memories.IsCheckedChanged += (_, _) => Update(); prompts.IsCheckedChanged += (_, _) => Update(); settings.IsCheckedChanged += (_, _) => Update();
        NativeExportSelection? selection = null;
        cancel.Click += (_, _) => dialog.Dismiss();
        next.Click += (_, _) =>
        {
            selection ??= new(conversations.IsChecked == true, memories.IsChecked == true, prompts.IsChecked == true, settings.IsChecked == true);
            dialog.Dismiss("export");
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(next); dialog.Section.Children.Add(dialog.Footer);
        return await ShowArchiveDialogAsync(dialog, cancel) == "export" ? selection : null;
    }

    internal async Task ArchiveProgressAsync(string title, Func<Task> operation)
    {
        var dialog = new MaterialPageDialog(title, host.ReducedMotion) { CanDismiss = false };
        var spinner = new MaterialCircularProgress(40, 4, host.ReducedMotion) { Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
        spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
        dialog.Section.Children.Add(spinner);
        var shown = ShowArchiveDialogAsync(dialog, dialog);
        try { await operation(); }
        finally
        {
            if (!shown.IsCompleted) { dialog.CanDismiss = true; dialog.Dismiss(); }
            await shown;
        }
    }

    private async Task ArchiveResultAsync(string title, NativeArchiveResult result)
    {
        var dialog = new MaterialPageDialog(title, host.ReducedMotion);
        dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Conversations"), result.Conversations)));
        if (result.Memories != 0) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Memories and Skills"), result.Memories)));
        if (result.SystemPrompts != 0) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("System Prompts"), result.SystemPrompts)));
        if (result.Settings != 0) dialog.Section.Children.Add(ArchiveText(UiText.Detail(UiText.Get("Settings"), result.Settings)));
        foreach (string warning in result.Warnings) dialog.Section.Children.Add(ArchiveText(warning));
        var close = MaterialControls.DialogAction("Close", "CloseArchiveResult"); close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        await ShowArchiveDialogAsync(dialog, dialog);
    }

    private static TextBlock ArchiveText(string text) => new()
    { Text = text, FontSize = 13, LineHeight = 19, LetterSpacing = .25, FontWeight = FontWeight.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
}
