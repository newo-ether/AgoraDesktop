namespace AgoraDesktop;

public partial class MainWindow
{
    private async void OpenStorageSettings(DesktopSettingsPage source)
    {
        if (_settingsNavigation == null || _archiveActivity.Busy || _settingsPage != source ||
            _settingsDestination != "data" || _closingRuntime || _windowClosed) return;
        var storage = new StorageSettings(_runtime.Paths.Root, _runtime.Store.ReadFootprints, this, _archiveActivity, Archives);
        await storage.OpenAsync();
    }
}
