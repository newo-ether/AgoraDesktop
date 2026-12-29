namespace AgoraDesktop;

public partial class MainWindow : IProviderSettingsHost
{
    void IProviderSettingsHost.ModelsChanged(string? previous, string? current) =>
        ProviderModelsChanged(previous, current);

    private void RestoreActiveProvider()
    {
        try { _runtime.RefreshProviderBindings(); }
        catch (System.Exception error) { Notice(UiText.Detail(UiText.Get("Could not restore the model"), error.GetType().Name)); }
    }
}
