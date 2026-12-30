namespace AgoraDesktop;

public partial class MainWindow : IProviderSettingsHost
{
    void IProviderSettingsHost.ModelsChanged(string? previous, string? current) =>
        ProviderModelsChanged(previous, current);

    private async System.Threading.Tasks.Task RestoreActiveProviderAsync()
    {
        try { await _providerSession.Sync.ReadAsync(() => { _runtime.RefreshProviderBindings(); return true; }); }
        catch (System.Exception error)
        {
            if (!_closingRuntime && !_windowClosed)
                Notice(UiText.Detail(UiText.Get("Could not restore the model"), error.GetType().Name));
        }
    }
}
