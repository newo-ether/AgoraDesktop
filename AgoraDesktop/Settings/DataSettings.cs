using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

internal sealed class DataSettings(IArchiveTransfer transfer, IBackupSettings backups, IArchiveHost host,
    string root, Func<IStorageProvider> storage, ReadFootprints read, Func<string?> focusedName)
{
    private const string ContentIcon = RoundedIcons.Storage;
    private const string ImportIcon = RoundedIcons.Download;
    private const string ExportIcon = RoundedIcons.Upload;
    private ArchiveTransfer? archives;
    private ArchiveTransfer Archives => archives ??= new(transfer, Activity, host, root, storage());
    internal ArchiveActivity Activity { get; } = new();

    internal Task ImportArchiveDialogAsync(string path) => Archives.ImportArchiveDialogAsync(path);

    internal void Render(DesktopSettingsPage page)
    {
        string? focused = focusedName();
        var body = page.Body;
        body.Children.Clear();
        body.Children.Add(DesktopSettingsPage.Group("Data Control",
            DesktopSettingsPage.Row("SettingsImport", UiText.Get("Import Data"), UiText.Get("Restore from a previous .agora export file."), ImportIcon, async () => await Archives.ImportArchivePickerAsync(page)),
            DesktopSettingsPage.Row("SettingsExport", UiText.Get("Export Data"), UiText.Get("Save conversations, memories, prompts, and settings to a file."), ExportIcon, async () => await Archives.ExportArchivePickerAsync(page)),
            DesktopSettingsPage.Row("SettingsStorage", UiText.Get("Storage"), UiText.Get("See what uses space and clean up conversations"),
                ContentIcon, async () =>
                {
                    if (Activity.Busy || !host.IsCurrent(page)) return;
                    var storage = new StorageSettings(root, read, host, Activity, Archives);
                    await storage.OpenAsync();
                })));
        body.Children.Add(DesktopSettingsPage.Group("Third-Party Import",
            DesktopSettingsPage.Row("SettingsImportChatGPT", UiText.Get("Import from ChatGPT"), UiText.Get("Import conversations from a ChatGPT export .zip file."),
                ImportIcon, async () => await Archives.PickExternalHistoryAsync(page, false)),
            DesktopSettingsPage.Row("SettingsImportClaude", UiText.Get("Import from Claude"), UiText.Get("Import conversations from a Claude export .zip file."),
                ImportIcon, async () => await Archives.PickExternalHistoryAsync(page, true))));
        body.Children.Add(new BackupSettingsSection(backups, Activity, host, page));
        if (focused is not null) page.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focused)?.Focus();
    }
}
