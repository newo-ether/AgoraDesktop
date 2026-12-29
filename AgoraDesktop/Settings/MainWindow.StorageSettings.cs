using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static AgoraDesktop.UiText;
using static AgoraDesktop.MaterialStats;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task PickExternalHistoryAsync(bool claude)
    {
        if (!CanPickArchive) return;
        _backupPicking = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Get(claude ? "Import from Claude" : "Import from ChatGPT"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ZIP / JSON") { Patterns = ["*.zip", "*.json"] }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            if (_windowClosed || _closingRuntime) return;
            var path = file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a downloaded local archive."));
            await _archiveActivity.RunAsync(() => ImportExternalHistoryAsync(path, claude));
        }
        catch (Exception error) { Notice(Get("Import failed") + " · " + Get(error.Message)); }
        finally { _backupPicking = false; }
    }

    private async Task ImportExternalHistoryAsync(string path, bool claude)
    {
        ExternalHistory? history = null;
        try
        {
            await ArchiveProgressAsync(Get("Loading…"), async () =>
                history = await Task.Run(() => ExternalHistory.PrepareAsync(path, claude, Path.Combine(_runtime.Paths.Root, "archive-work"))));
            if (history is null || _windowClosed || _closingRuntime) return;
            var preview = new WebPageDialog(Get("Import Preview"), ReducedMotion);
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
                result = await _runtime.ImportArchiveAsync(archive, new NativeImportSelection());
            });
            if (_windowClosed || _closingRuntime) return;
            await ReloadAsync();
            await ArchiveResultAsync(Get("Import Successful"), result!);
        }
        finally
        {
            try { history?.Dispose(); }
            catch (IOException error) { Notice(error.Message); }
        }
    }

    private static string StorageBytes(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1e9:0.##} GB", >= 1_000_000 => $"{n / 1e6:0.##} MB",
        >= 1000 => $"{n / 1e3:0.#} kB", _ => n + " B"
    };

    private static readonly string[] StorageParts = ["Database", "Attachments", "Memory", "Skills", "Temporary Files"];

    // Keep the measured figures mounted while the next scan is running. Only the
    // numeric slots swap to capsules; the previous distribution remains readable.
    internal sealed class StorageSummary : StackPanel
    {
        private readonly MaterialLoadingValue total;
        private readonly MaterialLoadingValue[] values = new MaterialLoadingValue[StorageParts.Length];
        private readonly WebCrossfade track;
        private readonly StackPanel distribution = new() { Spacing = 16 };
        private long[]? previous;

        internal StorageSummary(bool reduced)
        {
            Spacing = 16;
            total = new MaterialLoadingValue(StatText("", 28, bold: true), 120, 28, true, reduced, "StorageTotalPlaceholder")
                { MinHeight = 36 };
            Children.Add(total);
            track = new WebCrossfade(MaterialShimmer.Fill(1, 12, reduced, "StorageTrackPlaceholder"), reduced ? 0 : 200);
            distribution.Children.Add(track);
            var legend = new StackPanel { Spacing = 6 };
            for (int i = 0; i < StorageParts.Length; i++)
            {
                var amount = StatText("", 13, "Muted");
                amount.FontWeight = FontWeight.Normal;
                values[i] = new MaterialLoadingValue(amount, 44, 12, true, reduced,
                    "BreakdownValuePlaceholder" + i, HorizontalAlignment.Right);
                legend.Children.Add(LegendRow(i, Get(StorageParts[i]), values[i]));
            }
            distribution.Children.Add(legend);
            EnableStaleFade(distribution, reduced);
            Children.Add(distribution);
        }

        internal void Refresh(bool loading, long[]? sizes = null)
        {
            if (sizes != null)
            {
                previous = sizes;
                track.Update(BreakdownTrack(sizes));
            }
            if (previous == null) return;
            total.Update(StorageBytes(previous.Sum()), loading);
            for (int i = 0; i < values.Length; i++) values[i].Update(StorageBytes(previous[i]), loading);
            distribution.Opacity = loading ? .45 : 1;
        }
    }

    private static void EnableStaleFade(Control view, bool reduced)
    {
        if (!reduced) view.Transitions = [new DoubleTransition { Property = OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(250), Easing = MotionClock.Standard }];
    }

    // SettingsStoragePage: PlaceholderRow and TotalGroup before the first scan returns.
    private static Border StoragePlaceholderRow(bool reduced)
    {
        var labels = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(MaterialShimmer.Placeholder(160, 14, reduced));
        labels.Children.Add(MaterialShimmer.Placeholder(80, 12, reduced));
        var size = MaterialShimmer.Placeholder(48, 14, reduced);
        size.HorizontalAlignment = HorizontalAlignment.Right;
        size.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnDefinitions = new("*,16,Auto") };
        grid.Children.Add(labels);
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        var row = new Border { Padding = new Thickness(16), Child = grid };
        row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        return row;
    }

    private (string Name, long Size)[] StorageSizes(long mediaBytes, CancellationToken token)
    {
        long Folder(string name)
        {
            string path = Path.Combine(_runtime.Paths.Root, name);
            if (!Directory.Exists(path)) return 0;
            return new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            }).Sum(f =>
            {
                token.ThrowIfCancellationRequested();
                return f.Exists ? f.Length : 0;
            });
        }
        long db = Directory.EnumerateFiles(_runtime.Paths.Root, "*.sqlite*").Sum(f => new FileInfo(f).Length);
        return [("Database", db), ("Attachments", mediaBytes), ("Memory", Folder("memories")),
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
        var items = new Dictionary<string, MaterialExpandableRow>();
        void Back()
        {
            if (selected.Count > 0) { selected.Clear(); UpdateSelection(); }
            else NavigateSettings("data");
        }
        Page page = null!;
        page = new Page(Get("Storage"), Back, () => ReducedMotion);
        _settingsDestination = "storage"; _settingsPage = page;
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
        page.HeaderActions.Children.Add(remove);
        CancellationTokenSource? loading = null;
        page.DetachedFromVisualTree += (_, _) => loading?.Cancel();
        var summary = new StorageSummary(ReducedMotion);
        var totalGroup = Page.Group("Total", StatCard(summary));
        var conversations = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        EnableStaleFade(conversations, ReducedMotion);
        bool hasReport = false;
        async Task Load()
        {
            if (!ReferenceEquals(page, _settingsPage)) return;
            if (hasReport)
            {
                summary.Refresh(true);
                conversations.Opacity = .45;
            }
            else
            {
                page.Body.Children.Clear();
                page.Body.Children.Add(totalGroup);
                page.Body.Children.Add(conversations);
                conversations.Content = Page.Group("Conversations",
                    Enumerable.Range(0, 3).Select(_ => (Control)StoragePlaceholderRow(ReducedMotion)).ToArray());
            }
            loading?.Cancel();
            using var pending = loading = new CancellationTokenSource();
            var token = pending.Token;
            try
            {
                var data = await Task.Run(() =>
                {
                    var result = _runtime.Store.ReadFootprints(out long mediaBytes, token);
                    return (StorageSizes(mediaBytes, token), result);
                }, token);
                if (!token.IsCancellationRequested && ReferenceEquals(page, _settingsPage))
                {
                    var (sizes, report) = data;
                    rows = report;
                    hasReport = true;
                    summary.Refresh(false, sizes.Select(part => part.Size).ToArray());
                    Render();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                if (hasReport) summary.Refresh(false);
                else
                {
                    page.Body.Children.Clear();
                    page.Body.Children.Add(Page.Group("Storage",
                        Page.Row("RetryStorage", Get("Retry"), "", RoundedIcons.Refresh, async () => await Load())));
                }
                Notice(error.Message);
            }
            finally
            {
                if (ReferenceEquals(loading, pending))
                {
                    loading = null;
                    conversations.Opacity = 1;
                }
            }
        }
        remove.Click += async (_, _) =>
        {
            var pending = rows.Where(r => selected.Contains(r.Chat.Id)).ToArray();
            if (pending.Length == 0 || _backupPicking) return;
            if (!await ConfirmDestructiveActionAsync(Get("Delete %1$d Conversations?").Replace("%1$d", pending.Length.ToString()),
                Get("This permanently deletes the selected conversations and their subagents."), "Delete", "Cancel") ||
                !ReferenceEquals(page, _settingsPage)) return;
            _backupPicking = true;
            try
            {
                await _archiveActivity.RunAsync(() => ArchiveProgressAsync(Get("Deleting…"), async () =>
                {
                    foreach (var row in pending)
                    {
                        await DeleteChatAndDraftsAsync(row.Chat);
                        selected.Remove(row.Chat.Id);
                    }
                }));
            }
            catch (Exception error) { Notice(error.Message); }
            finally
            {
                _backupPicking = false;
                try { if (!_closingRuntime && !_windowClosed) { await ReloadAsync(); await Load(); } }
                catch (Exception error) { Notice(error.Message); }
            }
        };
        void UpdateSelection()
        {
            remove.IsVisible = selected.Count > 0;
            page.Heading.Text = selected.Count > 0 ? Get("%1$d Selected").Replace("%1$d", selected.Count.ToString()) : Get("Storage");
            foreach (var (id, item) in items) item.SetSelection(selected.Count > 0, selected.Contains(id));
        }
        static Control BreakdownBytes((string Name, long Size)[] parts, double gap) =>
            Breakdown(parts.Select(x => (Get(x.Name), x.Size, StorageBytes(x.Size))).ToArray(), gap);

        void Render()
        {
            items.Clear();
            UpdateSelection();
            if (rows.Count == 0)
            {
                conversations.Content = Page.Group("Conversations", StatCard(StatText(Get("No conversations"), 16, "Muted")));
                return;
            }
            foreach (var row in rows)
            {
                var id = row.Chat.Id;
                var label = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0) };
                label.Children.Add(StatText(string.IsNullOrWhiteSpace(row.Chat.Title) ? Get("Untitled") : row.Chat.Title, 16));
                var count = StatText(Get("%1$d messages").Replace("%1$d", row.Messages.ToString()), 13, "Muted");
                count.FontWeight = FontWeight.Normal;
                label.Children.Add(count);
                var size = StatText(StorageBytes(row.Bytes), 13, "Primary");
                size.VerticalAlignment = VerticalAlignment.Center;
                items[id] = new MaterialExpandableRow("StorageConversation", label, size,
                    () => new Border { Padding = new Thickness(16, 0, 16, 16), Child = BreakdownBytes([
                        ("Text", row.Text), ("Tool Calls", row.Tools), ("Attachments", row.Attachments),
                        ("Embeddings", row.Embeddings), ("Metadata", row.Metadata)], 12) },
                    ReducedMotion, () =>
                    {
                        if (!selected.Add(id)) selected.Remove(id);
                        UpdateSelection();
                    });
            }
            StackPanel? group = null;
            DesktopPillTabs? tabs = null;
            tabs = new DesktopPillTabs([Get("Size"), Get("Messages")], "StorageSort", ReducedMotion, i =>
            {
                bySize = i == 0;
                tabs!.Select(i);
                Sort();
            }, height: 40);
            tabs.Select(bySize ? 0 : 1, false);
            var sort = Page.IconFieldRow("StorageSort", SettingsSymbols.Sort, "Sort by", tabs, gap: 6);
            group = Page.Group("Conversations", [sort, .. OrderedItems()]);
            conversations.Content = group;
            UpdateSelection();

            IEnumerable<MaterialExpandableRow> OrderedItems() => rows
                .OrderByDescending(r => bySize ? r.Bytes : r.Messages).ThenByDescending(r => r.Chat.LastUpdated)
                .Select(r => items[r.Chat.Id]);

            void Sort()
            {
                // Leave the section heading and tabs attached so the pill spring keeps running.
                const int firstRow = 2;
                var ordered = OrderedItems().ToArray();
                for (int i = 0; i < ordered.Length; ++i)
                    ordered[i].CornerRadius = Page.GroupCorners(i + 1, ordered.Length + 1);
                group!.Children.RemoveRange(firstRow, group.Children.Count - firstRow);
                group.Children.AddRange(ordered);
            }
        }
        await Load();
    }
}
