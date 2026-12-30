using System;
using System.Threading.Tasks;
using Agora.Execution;

namespace AgoraDesktop;

// Account and model synchronization lasts for the window. The individual
// catalog and model pages detach independently on every settings navigation.
internal sealed class ProviderSettingsSession : IDisposable
{
    internal ProviderModelSync Sync { get; }
    public ProviderCatalogSettings Catalog { get; }
    public ModelSettings Models { get; }
    public Task Pending => Sync.Pending;

    public ProviderSettingsSession(ProviderModelSync sync, IProviderCatalogEditor catalog, IModelSettings models,
        IProviderSettingsHost host, string deleteIcon)
    {
        Sync = sync;
        Catalog = new(catalog, sync, host, deleteIcon);
        Models = new(models, sync, host);
        sync.AccountChanged += Catalog.AccountChanged;
        sync.ModelsSynced += Models.ModelsSynced;
    }

    internal async Task RestoreAsync(Action refresh, ISettingsSurface surface)
    {
        Sync.Start();
        try { await Sync.ReadAsync(() => { refresh(); return true; }); }
        catch (Exception error)
        {
            if (!surface.Closing)
                surface.Notice(UiText.Detail(UiText.Get("Could not restore the model"), error.GetType().Name));
        }
    }

    public void Detach()
    {
        Catalog.Detach();
        Models.Detach();
    }

    public void Dispose()
    {
        Sync.AccountChanged -= Catalog.AccountChanged;
        Sync.ModelsSynced -= Models.ModelsSynced;
        Sync.Dispose();
        Detach();
    }
}
