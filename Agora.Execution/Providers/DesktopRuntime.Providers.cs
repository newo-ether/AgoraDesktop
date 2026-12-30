using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

/// <summary>
/// One entry of the desktop provider catalog: identity, wire protocol, base URL and the models the
/// user enabled for it. API keys deliberately live in <see cref="IProviderKeyVault"/> (Windows
/// Credential Manager), so this record and settings.json never carry a credential.
/// </summary>
public sealed record DesktopProviderInfo(string Name, ProviderProtocol Protocol, string BaseUrl, bool BuiltIn, IReadOnlyList<string> Models)
{
    // Preserve an imported OpenAI cache opt-out across edits, protocol changes and renames.
    internal bool? PromptCacheEnabled { get; init; }

    /// <summary>Custom providers and the local runner are configured by their base URL; the key-based
    /// built-ins are configured by having a key. Mirrors the phone's providerStatus rules.</summary>
    public bool IsUrlConfigured => !BuiltIn || Protocol == ProviderProtocol.Ollama;

    /// <summary>Built-in sign-in providers authenticate through a browser OAuth session instead of API keys.</summary>
    public bool IsAccountProvider => BuiltIn && DesktopProviderCatalog.IsAccountProvider(Name);
}

/// <summary>A selectable built-in provider the desktop can configure: display name, default base URL and wire protocol.</summary>
public sealed record DesktopProviderOption(string Name, string BaseUrl, ProviderProtocol Protocol);

public enum ProviderState { NotConfigured, NotSignedIn, SignedIn, Address, ApiKey, CredentialsUnavailable }

public readonly record struct ProviderAvailability(ProviderState State, string? Detail = null)
{
    public bool Configured => State is ProviderState.SignedIn or ProviderState.Address or ProviderState.ApiKey;
}

public sealed partial class DesktopRuntime : IProviderCatalogEditor, IProviderAccounts, IProviderModelSync, IModelSettings
{
    internal IRecordProtection LocalProtection =>
        ExecutionPlatform.Current.Protection(providerState.Keys.Vault is ISystemProviderKeyVault);

    IProviderAccountStatus? IProviderAccounts.GetAccount(string providerName) => GetAccount(providerName);
    IProviderModelSync? IProviderAccounts.CaptureAccountSync(string name, OAuthAccountState expected) =>
        modelCatalog.Sync.CaptureAccountSync(name, expected);
    IModelSelection IModelSettings.ReadSelection() => modelCatalog.ReadSelection();
    IProviderConnectionEdit? IProviderCatalogEditor.BeginConnectionEdit(DesktopProviderInfo? source, DesktopProviderOption? builtIn) =>
        connections.BeginConnectionEdit(source, builtIn);
    SettingsDeletion IProviderCatalogEditor.PrepareDeletion(DesktopProviderInfo expected) => connections.PrepareDeletion(expected);

    public event Action<string, OAuthAccountState>? AccountStateChanged
    {
        add => providerState.Accounts.AccountStateChanged += value;
        remove => providerState.Accounts.AccountStateChanged -= value;
    }

    public OpenAiChatConfiguration? ActiveConfiguration => providerState.ActiveConfiguration;
    public void RefreshProviderBindings() => providerState.RefreshProviderBindings();
    internal void SetAccountsForTest(ChatGptAccount? chatGpt = null, DeepSeekAccount? deepSeek = null, OpenCodeAccount? openCode = null) =>
        providerState.Accounts.SetAccountsForTest(chatGpt, deepSeek, openCode);
    public IOAuthAccount? GetAccount(string providerName) => providerState.Accounts.GetAccount(providerName);
    public void EnsureBuiltInProviderListed(string providerName) => connections.EnsureBuiltInProviderListed(providerName);
    public void StartAccountSignIn(string providerName) => providerState.Accounts.StartAccountSignIn(
        providerName, EnsureBuiltInProviderListed, name => GetProvider(name)?.IsAccountProvider == true);
    public void StartAccountSignOut(string providerName) => providerState.Accounts.StartAccountSignOut(providerName);
    public void CancelAccountAction(string providerName) => providerState.Accounts.CancelAccountAction(providerName);

    public IReadOnlyList<DesktopProviderPreset> ReadProviderPresets() => connections.ReadProviderPresets();
    public IReadOnlyList<DesktopProviderOption> ReadBuiltInProviderOptions() => connections.ReadBuiltInProviderOptions();
    public IReadOnlyList<DesktopProviderInfo> ReadProviders() => connections.ReadProviders();
    public DesktopProviderInfo? GetProvider(string name) => connections.GetProvider(name);
    public ProviderAvailability ProviderStatus(DesktopProviderInfo provider) => connections.ProviderStatus(provider);
    public void SaveProvider(DesktopProviderInfo provider) => connections.SaveProvider(provider);
    public void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId) =>
        connections.SaveProviderDraft(previous, provider, keys, activeId);
    public void RenameProvider(string oldName, string newName) => connections.RenameProvider(oldName, newName);
    public void DeleteProvider(string name) => connections.DeleteProvider(name);
    public void ReorderProviders(IReadOnlyList<string> order) => connections.ReorderProviders(order);
    public void SetProviderModels(string name, IReadOnlyList<string> models) => connections.SetProviderModels(name, models);

    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name) =>
        providerState.ReadProviderKeyState(name);
    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;
    public string? GetProviderKey(string name) => providerState.GetProviderKey(name);
    public void SetProviderKey(string name, string? key) => connections.SetProviderKey(name, key);
    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId) =>
        connections.CommitProviderKeys(name, keys, activeId);

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, HttpClient client,
        CancellationToken cancellationToken = default) => modelCatalog.Sync.SyncProviderModelsAsync(name, client, cancellationToken);
    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default) =>
        modelCatalog.Sync.SyncProviderModelsAsync(name, cancellationToken);
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetchedModels() => modelCatalog.Sync.ReadFetchedModels();
    public void SetFetchedModels(string provider, IReadOnlyList<string> models) => modelCatalog.Sync.SetFetchedModels(provider, models);
    public IReadOnlyList<DesktopModelReference> ReadEnabledModels() => modelCatalog.ReadEnabledModels();
    public void SetEnabledModels(IReadOnlyList<DesktopModelReference> references) => modelCatalog.SetEnabledModels(references);
    public DesktopModelNames ReadModelNames() => modelCatalog.ReadModelNames();
    public IReadOnlyDictionary<string, string> ReadModelAliases() => modelCatalog.ReadModelAliases();
    public bool? ModelProviderNameOverride(DesktopModelReference model) => modelCatalog.ModelProviderNameOverride(model);
    public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName = null, ModelContextEdit? context = null) =>
        modelCatalog.SetModelAlias(model, alias, showProviderName, context);
    public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null) =>
        modelCatalog.SaveCustomModel(original, model, alias, showProviderName, context);
    public void SelectProviderModel(DesktopModelReference reference) => modelCatalog.ReadSelection().SelectDefault(reference);
    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false) => modelCatalog.ReadChatModels(modelId, webSelector);
    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        chatModels.SelectConversationModelAsync(conversation, model);
}
