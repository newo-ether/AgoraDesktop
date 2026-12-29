using System;
using System.Threading.Tasks;
using Agora.Execution;

namespace AgoraDesktop;

// Account and model synchronization lasts for the window. The individual
// catalog and model pages detach independently on every settings navigation.
internal sealed class ProviderSettingsSession : IDisposable
{
    private readonly ProviderModelSync sync;
    public ProviderCatalogSettings Catalog { get; }
    public ModelSettings Models { get; }
    public Task Pending => sync.Pending;

    public ProviderSettingsSession(ProviderModelSync sync, IProviderCatalogEditor catalog, IModelSettings models,
        IProviderSettingsHost host, string deleteIcon)
    {
        this.sync = sync;
        Catalog = new(catalog, sync, host, deleteIcon);
        Models = new(models, sync, host);
        sync.AccountChanged += Catalog.AccountChanged;
        sync.ModelsSynced += Models.ModelsSynced;
        sync.Start();
    }

    public void Detach()
    {
        Catalog.Detach();
        Models.Detach();
    }

    public void Dispose()
    {
        sync.AccountChanged -= Catalog.AccountChanged;
        sync.ModelsSynced -= Models.ModelsSynced;
        sync.Dispose();
        Detach();
    }
}
