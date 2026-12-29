using System.Text.Json;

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
    (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name);
    void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId);
    void ReorderProviders(IReadOnlyList<string> order);
    void DeleteProvider(string name);
    SettingsDeletion PrepareDeletion(DesktopProviderInfo expected);
}

public interface IProviderAccounts
{
    event Action<string, OAuthAccountState>? AccountStateChanged;
    IProviderAccountStatus? GetAccount(string providerName);
    void StartAccountSignIn(string providerName);
    void StartAccountSignOut(string providerName);
    void CancelAccountAction(string providerName);
}

public interface IProviderModelSync
{
    Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken);
}

public interface ICustomModelEditor
{
    DesktopModelNames ReadModelNames();
    bool? ModelProviderNameOverride(DesktopModelReference model);
    int? ModelContextOverride(DesktopModelReference model);
    int DefaultContextWindow { get; }
    void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName, ModelContextEdit? context);
    void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null);
}

public interface IModelSettings : ICustomModelEditor, IProviderCatalogReader
{
    IReadOnlyList<DesktopModelReference> ReadEnabledModels();
    IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetchedModels();
    (string Provider, string Model) ReadActiveSelection();
    void SetEnabledModels(IReadOnlyList<DesktopModelReference> references);
    void SelectProviderModel(DesktopModelReference reference);
}

public sealed partial class DesktopRuntime : IProviderCatalogEditor, IProviderAccounts, IProviderModelSync, IModelSettings
{
    IProviderAccountStatus? IProviderAccounts.GetAccount(string providerName) => GetAccount(providerName);

    int ICustomModelEditor.DefaultContextWindow => ReadGenerationDefaults().ContextWindow!.Value;

    (string Provider, string Model) IModelSettings.ReadActiveSelection()
    {
        var root = Settings.Read().Element;
        string Value(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
        return (Value("activeProvider"), Value("activeModel"));
    }
}
