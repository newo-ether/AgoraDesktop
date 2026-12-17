using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task PickExternalHistoryAsync(bool claude)
    {
        if (_backupPicking) return;
        _backupPicking = true;
        ExternalHistory? history = null;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Get(claude ? "Import from Claude" : "Import from ChatGPT"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ZIP / JSON") { Patterns = ["*.zip", "*.json"] }]
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new NotSupportedException("Select a downloaded local archive.");
            await ArchiveProgressAsync(Get("Loading…"), async () =>
                history = await Task.Run(() => ExternalHistory.PrepareAsync(path, claude, Path.Combine(_runtime.Paths.Root, "archive-work"))));
            if (history is null) return;
            var preview = new WebPageDialog(Get("Import Preview"), ReducedMotion);
            preview.Section.Children.Add(ArchiveText(Path.GetFileName(path)));
            preview.Section.Children.Add(ArchiveText(Get("Conversations") + "   " + history.Conversations));
            preview.Section.Children.Add(ArchiveText(Get("Messages") + "   " + history.Messages));
            if (history.Skipped > 0)
                preview.Section.Children.Add(ArchiveText(Get("Skipped items or unsupported attachments") + "   " + history.Skipped));
            var cancel = PageDialogAction(Get("Cancel"), "CancelHistoryImport");
            var import = PageDialogAction(Get("Import"), "ConfirmHistoryImport");
            cancel.Click += (_, _) => preview.Dismiss();
            import.Click += (_, _) => preview.Dismiss("import");
            preview.Footer.Children.Add(cancel); preview.Footer.Children.Add(import);
            preview.Section.Children.Add(preview.Footer);
            if (await OpenPageDialogAsync(preview, preview) != "import") return;
            NativeArchiveResult? result = null;
            await ArchiveProgressAsync(Get("Importing…"), async () =>
            {
                using var archive = await Task.Run(() => new NativeArchive(history.Path));
                result = await _runtime.ImportArchiveAsync(archive, new NativeImportSelection());
            });
            await ReloadAsync();
            await ArchiveResultAsync(Get("Import Successful"), result!);
        }
        catch (Exception error) { Notice(Get("Import failed") + " · " + Get(error.Message)); }
        finally
        {
            _backupPicking = false;
            try { history?.Dispose(); }
            catch (IOException error) { Notice(error.Message); }
        }
    }

    private static string StorageBytes(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1e9:0.##} GB", >= 1_000_000 => $"{n / 1e6:0.##} MB",
        >= 1000 => $"{n / 1e3:0.#} kB", _ => n + " B"
    };

    private (string Name, long Size)[] StorageSizes()
    {
        long Folder(string name)
        {
            string path = Path.Combine(_runtime.Paths.Root, name);
            if (!Directory.Exists(path)) return 0;
            return new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            }).Sum(f => f.Exists ? f.Length : 0);
        }
        long db = Directory.EnumerateFiles(_runtime.Paths.Root, "*.sqlite*").Sum(f => new FileInfo(f).Length);
        return [("Database", db), ("Attachments", Folder("media")), ("Memory", Folder("memories")),
            ("Skills", Folder("skills")), ("Temporary Files", Folder("archive-work") + Folder("cache"))];
    }

    private async void OpenStorageSettings()
    {
        if (_settingsNavigation == null || _backupPicking || _settingsDestination != "data") return;
        var selected = new HashSet<string>();
        bool bySize = true;
        var remove = MaterialControls.IconButton("DeleteSelectedChats", Get("Delete"), SettingsControls.Glyph(RoundedIcons.Delete), 48);
        remove.IsVisible = false;
        IReadOnlyList<ConversationFootprint> rows = [];
        (string Name, long Size)[] sizes = [];
        var expanded = new HashSet<string>();
        Page? page = null;
        void Back()
        {
            if (selected.Count > 0) { selected.Clear(); Render(); }
            else NavigateSettings("data");
        }
        page = new Page(Get("Storage"), Back, () => ReducedMotion);
        _settingsDestination = "storage"; _settingsPage = page;
        _settingsNavigation.Navigate(page, true, RestoreSettingsFocus);
        page.HeaderActions.Children.Add(remove);
        async Task Load()
        {
            (sizes, rows) = await Task.Run(() => (StorageSizes(), _runtime.Store.ReadFootprints()));
            if (ReferenceEquals(page, _settingsPage)) Render();
        }
        remove.Click += async (_, _) =>
        {
            var pending = rows.Where(r => selected.Contains(r.Chat.Id)).ToArray();
            if (pending.Length == 0 || _backupPicking) return;
            if (!await ShellConfirmAsync(Get("Delete %1$d Conversations?").Replace("%1$d", pending.Length.ToString()),
                Get("This permanently deletes the selected conversations and their subagents."), "Delete", "Cancel") ||
                !ReferenceEquals(page, _settingsPage)) return;
            _backupPicking = true;
            try
            {
                await ArchiveProgressAsync(Get("Deleting…"), async () =>
                {
                    foreach (var row in pending)
                    {
                        await DeleteChatAndDraftsAsync(row.Chat);
                        selected.Remove(row.Chat.Id);
                    }
                });
            }
            catch (Exception error) { Notice(error.Message); }
            finally
            {
                _backupPicking = false;
                try { await ReloadAsync(); await Load(); }
                catch (Exception error) { Notice(error.Message); }
            }
        };
        void Render()
        {
            if (page is null) return;
            remove.IsVisible = selected.Count > 0;
            page.Heading.Text = selected.Count > 0 ? Get("%1$d Selected").Replace("%1$d", selected.Count.ToString()) : Get("Storage");
            page.Body.Children.Clear();
            var total = sizes.Sum(s => s.Size);
            var summary = new StackPanel { Spacing = 6 };
            summary.Children.Add(StatText(StorageBytes(total), 28, bold: true));
            var track = new Grid { Height = 12, ColumnSpacing = 2, Margin = new Thickness(0, 6) };
            summary.Children.Add(track);
            foreach (var (name, bytes) in sizes)
            {
                double opacity = 1 - .16 * Array.FindIndex(sizes, f => f.Name == name);
                if (bytes > 0)
                {
                    var segment = StatCard(new Grid(), "Primary", 0); segment.Opacity = opacity;
                    Grid.SetColumn(segment, track.ColumnDefinitions.Count);
                    track.ColumnDefinitions.Add(new ColumnDefinition(bytes / (double)total, GridUnitType.Star));
                    track.Children.Add(segment);
                }
                var line = new DockPanel();
                var dot = StatCard(new Grid(), "Primary", 0);
                dot.Width = dot.Height = 9; dot.Opacity = opacity; dot.Margin = new Thickness(0, 0, 8, 0);
                var size = StatText(StorageBytes(bytes), 12, "Muted");
                DockPanel.SetDock(size, Dock.Right);
                line.Children.Add(dot); line.Children.Add(size); line.Children.Add(StatText(Get(name)));
                summary.Children.Add(line);
            }
            page.Body.Children.Add(Page.Group("Total", StatCard(summary)));
            var controls = new List<Control>();
            if (rows.Count == 0) controls.Add(StatCard(StatText(Get("No conversations"), 16, "Muted")));
            else
            {
                var order = Page.Row("StorageSort", Get("Sort by"), "", null, () => { bySize = !bySize; Render(); },
                    StatText(Get(bySize ? "Size" : "Messages"), 14, "Primary"));
                controls.Add(order);
            }
            foreach (var row in rows.OrderByDescending(r => bySize ? r.Bytes : r.Messages).ThenByDescending(r => r.Chat.LastUpdated))
            {
                string id = row.Chat.Id;
                var check = new CheckBox { IsChecked = selected.Contains(id), Classes = { "interactionChoice" }, MinWidth = 32 };
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) selected.Add(id); else selected.Remove(id);
                    remove.IsVisible = selected.Count > 0;
                    page.Heading.Text = selected.Count == 0 ? Get("Storage") : Get("%1$d Selected").Replace("%1$d", selected.Count.ToString());
                };
                var label = new StackPanel { Spacing = 4 };
                label.Children.Add(StatText(string.IsNullOrWhiteSpace(row.Chat.Title) ? Get("Untitled") : row.Chat.Title, 16));
                label.Children.Add(StatText($"{row.Messages} {Get("Messages")} · {StorageBytes(row.Bytes)}", 13, "Muted"));
                if (expanded.Contains(id))
                    foreach (var (name, amount) in new[] { ("Text", row.Text), ("Tool Calls", row.Tools), ("Metadata", row.Metadata) })
                        label.Children.Add(StatText(Get(name) + "   " + StorageBytes(amount), 13, "Muted"));
                var detail = new Button { Content = label, Classes = { "preview" }, Padding = new Thickness(8, 4),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                detail.Click += (_, _) =>
                {
                    if (selected.Count > 0) check.IsChecked = !check.IsChecked;
                    else { if (!expanded.Add(id)) expanded.Remove(id); Render(); }
                };
                var group = new DockPanel(); group.Children.Add(check); group.Children.Add(detail);
                controls.Add(StatCard(group, padding: 12));
            }
            page.Body.Children.Add(Page.Group("Conversations", controls.ToArray()));
        }
        try { await Load(); }
        catch (Exception error) { if (page == _settingsPage) Notice(error.Message); }
    }
}
