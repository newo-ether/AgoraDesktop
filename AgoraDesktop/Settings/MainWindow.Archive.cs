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

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly ArchiveActivity _archiveActivity = new();

    private bool CanPickArchive => !_windowClosed && !_closingRuntime && !_backupPicking &&
        _settingsDestination == "data" && _pageDialog == null;

    private Task<string?> ShowArchiveDialogAsync(WebPageDialog dialog, Control focus) =>
        _archiveActivity.ShowAsync(dialog, () => OpenPageDialogAsync(dialog, focus));

    private async Task ImportArchivePickerAsync()
    {
        if (!CanPickArchive) return;
        _backupPicking = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = UiText.Get("Import") + " .agora", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType(UiText.Get("Agora archive")) { Patterns = ["*.agora"] }] });
            if (files.Count == 0) return;
            using var file = files[0];
            if (_windowClosed || _closingRuntime) return;
            string path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a downloaded local archive."));
            await ImportArchiveDialogAsync(path);
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Import failed"), error.Message)); }
        finally { _backupPicking = false; }
    }

    internal Task ImportArchiveDialogAsync(string path) =>
        _archiveActivity.RunAsync(() => ImportArchiveAsync(path));

    private async Task ImportArchiveAsync(string path)
    {
        NativeArchive? archive = null;
        NativeArchivePreview? preview = null;
        try
        {
            await ArchiveProgressAsync(UiText.Get("Loading…"), async () =>
            {
                await Task.Run(() => { archive = new NativeArchive(path); preview = _runtime.PreviewArchive(archive); });
            });
        }
        catch { archive?.Dispose(); throw; }
        using (archive)
        {
            if (archive is null || preview is null || _windowClosed || _closingRuntime) return;
            var dialog = new WebPageDialog(UiText.Get("Import") + " .agora", ReducedMotion);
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
            cancel.Click += (_, _) => dialog.Dismiss(); import.Click += (_, _) => dialog.Dismiss("import");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(import); dialog.Section.Children.Add(dialog.Footer);
            string? choice = await ShowArchiveDialogAsync(dialog, dialog);
            if (choice != "import") return;
            NativeArchiveResult? result = null;
            await ArchiveProgressAsync(UiText.Get("Importing…"), async () => result = await _runtime.ImportArchiveAsync(archive,
                new(Strategy("conversations"), Strategy("memories"), Strategy("system_prompts"), Strategy("settings"))));
            if (_windowClosed || _closingRuntime) return;
            if (Strategy("conversations") != NativeImportStrategy.Skip) SelectConversation(null);
            ApplyAppearance();
            await ReloadAsync();
            await ArchiveResultAsync(result!.Warnings.Any(warning => warning.StartsWith("Memories category failed:", StringComparison.Ordinal))
                ? UiText.Get("Import incomplete") : UiText.Get("Import complete"), result);
        }
    }

    private Func<NativeImportStrategy> AddArchiveStrategy(WebPageDialog dialog, string label, string prefix, string warningText)
    {
        var strategies = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 16, 0, 0) };
        var heading = ArchiveText(label); heading.Margin = default; strategies.Children.Add(heading);
        string group = prefix == "Archive" ? "archive-strategy" : prefix + "-strategy";
        var skip = new MaterialRadioButton { Name = prefix + "Skip", Content = UiText.Get("Skip"), GroupName = group, HorizontalAlignment = HorizontalAlignment.Stretch };
        var merge = new MaterialRadioButton { Name = prefix + "Merge", Content = UiText.Get("Merge"), GroupName = group, IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var replace = new MaterialRadioButton { Name = prefix + "Replace", Content = UiText.Get("Replace"), GroupName = group, HorizontalAlignment = HorizontalAlignment.Stretch };
        strategies.Children.Add(skip); strategies.Children.Add(merge); strategies.Children.Add(replace); dialog.Section.Children.Add(strategies);
        var warning = ArchiveText(warningText); warning.IsVisible = false;
        warning.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Error"));
        replace.IsCheckedChanged += (_, _) => warning.IsVisible = replace.IsChecked == true;
        dialog.Section.Children.Add(warning);
        return () => skip.IsChecked == true ? NativeImportStrategy.Skip : replace.IsChecked == true ? NativeImportStrategy.Replace : NativeImportStrategy.Merge;
    }

    private async Task ExportArchivePickerAsync()
    {
        if (!CanPickArchive) return;
        _backupPicking = true;
        try
        {
            var selection = await ExportArchiveCategoriesAsync();
            if (selection is null || _windowClosed || _closingRuntime) return;
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("Export") + " .agora", SuggestedFileName = "Agora_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".agora", DefaultExtension = "agora",
                FileTypeChoices = [new FilePickerFileType(UiText.Get("Agora archive")) { Patterns = ["*.agora"] }]
            });
            if (file is null || _windowClosed || _closingRuntime) return;
            string path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a local destination."));
            await _archiveActivity.RunAsync(async () =>
            {
                NativeArchiveResult? result = null;
                await ArchiveProgressAsync(UiText.Get("Exporting…"), async () => result = await _runtime.ExportArchiveAsync(path, selection));
                await ArchiveResultAsync(UiText.Get("Export complete"), result!);
            });
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Export failed"), error.Message)); }
        finally { _backupPicking = false; }
    }

    private async Task<NativeExportSelection?> ExportArchiveCategoriesAsync()
    {
        var dialog = new WebPageDialog(UiText.Get("Export") + " .agora", ReducedMotion);
        var conversations = new MaterialCheckBox { Name = "ExportConversations", Content = UiText.Get("Conversations"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var memories = new MaterialCheckBox { Name = "ExportMemories", Content = UiText.Get("Memories and Skills"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var prompts = new MaterialCheckBox { Name = "ExportPrompts", Content = UiText.Get("System Prompts"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var settings = new MaterialCheckBox { Name = "ExportSettings", Content = UiText.Get("Settings"), IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        dialog.Section.Children.Add(conversations); dialog.Section.Children.Add(memories); dialog.Section.Children.Add(prompts); dialog.Section.Children.Add(settings);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelArchiveExport"); var next = MaterialControls.DialogAction("Export", "ConfirmArchiveExport");
        void Update() => next.IsEnabled = conversations.IsChecked == true || memories.IsChecked == true || prompts.IsChecked == true || settings.IsChecked == true;
        conversations.IsCheckedChanged += (_, _) => Update(); memories.IsCheckedChanged += (_, _) => Update(); prompts.IsCheckedChanged += (_, _) => Update(); settings.IsCheckedChanged += (_, _) => Update();
        cancel.Click += (_, _) => dialog.Dismiss(); next.Click += (_, _) => dialog.Dismiss("export");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(next); dialog.Section.Children.Add(dialog.Footer);
        return await ShowArchiveDialogAsync(dialog, cancel) is null ? null : new(conversations.IsChecked == true, memories.IsChecked == true, prompts.IsChecked == true, settings.IsChecked == true);
    }

    private async Task ArchiveProgressAsync(string title, Func<Task> operation)
    {
        var dialog = new WebPageDialog(title, ReducedMotion) { CanDismiss = false };
        var spinner = new WebCircularProgress(40, 4, ReducedMotion) { Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
        spinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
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
        var dialog = new WebPageDialog(title, ReducedMotion);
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
