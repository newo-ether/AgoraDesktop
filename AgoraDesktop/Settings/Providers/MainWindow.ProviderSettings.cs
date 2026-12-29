using System.Threading.Tasks;

namespace AgoraDesktop;

public partial class MainWindow : IProviderSettingsHost
{
    private const string ChevronUpIcon = RoundedIcons.KeyboardArrowUp;
    private const string ChevronDownIcon = RoundedIcons.KeyboardArrowDown;
    private ProviderCatalogSettings _providers = null!;
    private ModelSettings _models = null!;
    private ProviderModelSync _providerSync = null!;

    private void InitializeAccountSubscription()
    {
        _providerSync = new(_runtime, _runtime);
        _providers = new(_runtime, _runtime, this, DeleteGeometry);
        _models = new(_runtime, _providerSync, this);
        _providerSync.AccountChanged += _providers.AccountChanged;
        _providerSync.ModelsSynced += _models.ModelsSynced;
        _providerSync.Start();
    }

    private void StopProviderAccounts()
    {
        _providerSync.Dispose();
        DetachProviderPages();
    }

    private void DetachProviderPages()
    {
        _providers.Detach();
        _models.Detach();
    }

    void IProviderSettingsHost.ModelsChanged(string? previous, string? current) =>
        ProviderModelsChanged(previous, current);

    private void RestoreActiveProvider()
    {
        try { _runtime.RefreshProviderBindings(); }
        catch (System.Exception error) { Notice(UiText.Detail(UiText.Get("Could not restore the model"), error.GetType().Name)); }
    }
}
