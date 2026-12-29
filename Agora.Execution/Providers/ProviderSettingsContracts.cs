namespace Agora.Execution;

public interface IProviderCatalogReader
{
    IReadOnlyList<DesktopProviderInfo> ReadProviders();
    DesktopProviderInfo? GetProvider(string name);
    ProviderAvailability ProviderStatus(DesktopProviderInfo provider);
}

public interface IProviderCatalogEditor : IProviderCatalogReader
{
    IReadOnlyList<DesktopProviderOption> ReadBuiltInProviderOptions();
    IProviderConnectionEdit? BeginConnectionEdit(DesktopProviderInfo? source, DesktopProviderOption? builtIn = null);
    void ReorderProviders(IReadOnlyList<string> order);
    SettingsDeletion PrepareDeletion(DesktopProviderInfo expected);
}

public interface IProviderAccounts
{
    event Action<string, OAuthAccountState>? AccountStateChanged;
    IProviderAccountStatus? GetAccount(string providerName);
    void StartAccountSignIn(string providerName);
    void StartAccountSignOut(string providerName);
    void CancelAccountAction(string providerName);
    IProviderModelSync? CaptureAccountSync(string name, OAuthAccountState expected);
}

public interface IProviderModelSync
{
    Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken);
}

public interface ICustomModelEditor
{
    bool? ModelProviderNameOverride(DesktopModelReference model);
    int? ModelContextOverride(DesktopModelReference model);
    int DefaultContextWindow { get; }
    void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName, ModelContextEdit? context);
    void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null);
}

public interface IModelSettings
{
    IModelSelection ReadSelection();
}

public interface IModelSelection : IProviderModelSync, ICustomModelEditor
{
    IReadOnlyList<DesktopProviderInfo> Providers { get; }
    IReadOnlyList<DesktopModelReference> Enabled { get; }
    IReadOnlyDictionary<string, IReadOnlyList<string>> Fetched { get; }
    DesktopModelNames Names { get; }
    DesktopModelReference? Active { get; }
    IReadOnlyList<string> ConfiguredProviders();
    ModelToggleResult SetEnabled(DesktopModelReference model, bool enabled);
    void SelectDefault(DesktopModelReference model);
}

public sealed record ModelToggleResult(DesktopModelReference? Selected, bool Unavailable);

public sealed partial class DesktopRuntime : IProviderCatalogEditor, IProviderAccounts, IProviderModelSync, IModelSettings
{
    IProviderAccountStatus? IProviderAccounts.GetAccount(string providerName) => GetAccount(providerName);

    IModelSelection IModelSettings.ReadSelection()
    {
        lock (automationGate) return new ModelSelection(this, ProviderRoot());
    }
}
