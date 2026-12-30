using System.Text.Json;
using System.Text.Json.Nodes;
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
    IProviderAccountStatus? IProviderAccounts.GetAccount(string providerName) => GetAccount(providerName);

    IModelSelection IModelSettings.ReadSelection()
    {
        lock (automationGate) return new ModelSelection(this, ProviderRoot());
    }

    public IReadOnlyList<DesktopProviderPreset> ReadProviderPresets() => DesktopProviderCatalog.ReadCatalog(
        NativeSettingsArchive.Capture(JsonNode.Parse(Settings.Read().Json)!.AsObject()).Values);

    /// <summary>
    /// The built-in providers a desktop user can add (the configurable subset of the catalog). Exposed
    /// publicly so the settings UI can offer them in the add-provider picker without reaching into the
    /// internal catalog.
    /// </summary>
    public IReadOnlyList<DesktopProviderOption> ReadBuiltInProviderOptions() =>
        [.. DesktopProviderCatalog.ConfigurableBuiltIns.Select(option => new DesktopProviderOption(option.Name, option.BaseUrl, option.Protocol))];

    /// <summary>
    /// The catalog in display order. Once the user has ever managed providers the saved array is the
    /// source of truth; before that the catalog is the built-ins plus any custom providers a phone
    /// import carried over, computed on the fly so settings.json stays untouched until first edit.
    /// </summary>
    public IReadOnlyList<DesktopProviderInfo> ReadProviders() => Providers(ProviderRoot());

    private JsonObject ProviderRoot() => JsonNode.Parse(Settings.Read().Json)!.AsObject();

    public DesktopProviderInfo? GetProvider(string name) => ReadProviders().FirstOrDefault(p => p.Name == name);

    public ProviderAvailability ProviderStatus(DesktopProviderInfo provider)
    {
        try
        {
            if (provider.IsAccountProvider && GetAccount(provider.Name) is { } account)
            {
                var state = account.State;
                return state.SignedIn && account.SignedIn ? new(ProviderState.SignedIn, state.Account) : new(ProviderState.NotSignedIn);
            }
            if (string.IsNullOrWhiteSpace(provider.BaseUrl)) return new(ProviderState.NotConfigured);
            if (provider.IsUrlConfigured) return new(ProviderState.Address, provider.BaseUrl.Trim());
            return GetProviderKey(provider.Name) is { Length: > 0 } ? new(ProviderState.ApiKey) : new(ProviderState.NotConfigured);
        }
        catch (Exception error) when (ProviderCatalogSnapshot.Unavailable(error)) { return new(ProviderState.CredentialsUnavailable); }
    }

    public void SaveProvider(DesktopProviderInfo provider) => EditProvider(provider.Name, _ => provider);

    private void EditProvider(string name, Func<DesktopProviderInfo?, DesktopProviderInfo?> change, bool prune = true)
    {
        JsonObject before;
        DesktopProviderInfo? source;
        DesktopProviderInfo? provider;
        ProviderRevision revision;
        lock (automationGate)
        {
            before = ProviderRoot();
            source = Providers(before).FirstOrDefault(item => item.Name == name);
            provider = change(source);
            if (provider == null) return;
            revision = providerRevisions.GetValueOrDefault(name);
        }
        var connection = source == null || source with { Models = provider.Models } != provider;
        providerKeys.Commit(Settings, before, name, name, null, null, root =>
        {
            var providers = Providers(root);
            int index = providers.FindIndex(p => p.Name == name);
            SettingsDeletion.Require(revision == providerRevisions.GetValueOrDefault(name) &&
                (source == null ? index < 0 : index >= 0 && ConnectionEdit.Matches(root, source) &&
                    providers[index].Models.SequenceEqual(source.Models)));
            ProviderCatalogJson.Validate(providers, provider, index);
            if (index < 0) providers.Add(provider);
            else providers[index] = provider with { PromptCacheEnabled = providers[index].PromptCacheEnabled };
            ProviderCatalogJson.Write(root, providers);
            if (prune) PruneModels(root, provider);
        }, (root, key) => PrepareProviderEdit(root, name, name, key, connection));
    }

    public void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        ConnectionEdit.Save(this, previous, provider, keys, activeId);
    }

    public void RenameProvider(string oldName, string newName)
    {
        DesktopProviderInfo source;
        long revision;
        lock (automationGate)
        {
            if (oldName == newName || GetProvider(oldName) is not { } provider) return;
            source = provider;
            revision = providerRevisions.GetValueOrDefault(oldName).Connection;
        }
        var (keys, active) = ReadProviderKeyState(oldName);
        ConnectionEdit.Save(this, oldName, source with { Name = newName }, keys, active, expectedRevision: revision);
    }

    SettingsDeletion IProviderCatalogEditor.PrepareDeletion(DesktopProviderInfo expected)
    {
        lock (automationGate)
        {
            string name = expected.Name;
            expected = expected with { Models = expected.Models.ToArray() };
            var revision = providerRevisions.GetValueOrDefault(name);
            var account = GetAccount(name) as IAccountSession;
            var login = account?.Login;
            bool Current() => providerRevisions.GetValueOrDefault(name) == revision &&
                ReferenceEquals(GetAccount(name), account) && account?.Login == login;
            return new(() =>
            {
                DeleteProvider(name, expected, Current);
                return Task.CompletedTask;
            });
        }
    }

    public void DeleteProvider(string name) => DeleteProvider(name, null, null);

    private void DeleteProvider(string name, DesktopProviderInfo? expected, Func<bool>? current)
    {
        if (expected == null && DesktopProviderCatalog.IsAccountProvider(name))
            CancelAccountAction(name);
        JsonObject before;
        DesktopProviderInfo? source;
        long revision;
        bool Confirmed(DesktopProviderInfo? item) => expected == null || current!() && item != null &&
            item with { Models = expected.Models } == expected && item.Models.SequenceEqual(expected.Models);
        lock (automationGate)
        {
            before = ProviderRoot();
            source = Providers(before).FirstOrDefault(item => item.Name == name);
            revision = providerRevisions.GetValueOrDefault(name).Connection;
            if (expected == null && source == null) return;
            SettingsDeletion.Require(Confirmed(source));
        }
        providerKeys.Commit(Settings, before, name, null, [], null, root =>
        {
            var providers = Providers(root);
            SettingsDeletion.Require(providerRevisions.GetValueOrDefault(name).Connection == revision &&
                ConnectionEdit.Matches(root, source!) && Confirmed(providers.FirstOrDefault(p => p.Name == name)));
            providers.RemoveAll(p => p.Name == name);
            ProviderCatalogJson.Write(root, providers);
            MoveReferences(root, name, null);
        }, (root, key) => PrepareProviderEdit(root, name, null, key, cancelAccount: expected?.IsAccountProvider == true),
            () => SettingsDeletion.Require(current?.Invoke() != false));
    }

    private static void MoveReferences(JsonObject root, string oldName, string? name)
    {
        TaskProviderMap.Move(root, oldName, name);
        ModelCatalogEdit.MoveProvider(root, oldName, name);
    }

    /// <summary>Writes the catalog back in the given name order; any provider not mentioned keeps its
    /// position after the ordered ones.</summary>
    public void ReorderProviders(IReadOnlyList<string> order)
    {
        lock (automationGate)
        {
            var current = ReadProviders();
            var byName = current.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var reordered = new List<DesktopProviderInfo>();
            foreach (var name in order)
                if (byName.Remove(name, out var provider)) reordered.Add(provider);
            reordered.AddRange(current.Where(p => byName.ContainsKey(p.Name)));
            Settings.Update(root => ProviderCatalogJson.Write(root, reordered));
        }
    }

    public void SetProviderModels(string name, IReadOnlyList<string> models) =>
        EditProvider(name, provider => provider == null ? null : provider with { Models = models });

    /// <summary>Display aliases keyed by the "Provider:model" wire format, mirroring the phone's
    /// modelAliases map. Missing or blank entries use the inferred display name.</summary>
    public IReadOnlyDictionary<string, string> ReadModelAliases()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = Settings.Read().Element;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("modelAliases", out var saved)
            || saved.ValueKind != JsonValueKind.Object) return aliases;
        foreach (var property in saved.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } text)
                aliases[property.Name] = text;
        return aliases;
    }

    private static List<DesktopProviderInfo> Providers(JsonObject root) => ProviderCatalogJson.Read(root);
    private static string? Text(JsonObject? value, string key) => ProviderCatalogJson.Text(value, key);

    public bool? ModelProviderNameOverride(DesktopModelReference model) =>
        ProviderRoot()["modelProviderNames"]?[model.Prefixed]?.GetValue<bool>();

    public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName = null, ModelContextEdit? context = null) =>
        EditModel(null, model, model, alias, showProviderName, context, custom: false);

    public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null) =>
        EditModel(null, original, model, alias, showProviderName, context, custom: true);

    private void EditModel(ModelSelection? view, DesktopModelReference? original, DesktopModelReference? model,
        string? alias, bool? showProviderName, ModelContextEdit? context, bool custom)
    {
        if (original is null && model is null) throw new ArgumentNullException(nameof(model));
        if (!custom) ArgumentException.ThrowIfNullOrWhiteSpace(model!.Provider);
        if (model is not null) ArgumentException.ThrowIfNullOrWhiteSpace(model.Model);
        void Apply(JsonObject root)
        {
            var providers = custom || view != null ? Providers(root) : [];
            var display = alias;
            var show = showProviderName;
            view?.ValidateEdit(root, providers, original, model, ref display, ref show, context, custom);
            ModelCatalogEdit.Apply(root, providers, original, model, display, show, context, custom);
            if (original != model) ProviderCatalogJson.Write(root, providers);
        }

        if (original == model)
        {
            lock (automationGate) Settings.Update(Apply);
            return;
        }

        var affected = new[] { original?.Provider, model?.Provider }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var verify = CaptureCatalogOwners(affected);
        providerKeys.ReadPublished(Settings, root =>
        {
            lock (automationGate)
            {
                verify();
                Apply(root);
            }
            return (root, refresh: PrepareBindings(root));
        }, (expected, edit) =>
        {
            verify();
            return PublishCatalog(expected, edit.root, edit.refresh, affected);
        });
    }

    internal IRecordProtection LocalProtection => ExecutionPlatform.Current.Protection(vault is ISystemProviderKeyVault);

    private readonly ProviderKeyStore providerKeys;
    private IProviderKeyVault vault => providerKeys.Vault;

    // Read-only. A legacy entry is migrated only when the user commits an edit.
    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name)
    {
        return providerKeys.ReadPublished(Settings, root => providerKeys.Read(root, name));
    }

    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;

    public string? GetProviderKey(string name)
    {
        return providerKeys.ReadPublished(Settings, root => ActiveKey(root, name));
    }

    private string? ActiveKey(JsonObject root, string name) => providerKeys.Active(root, name);

    public void SetProviderKey(string name, string? key) =>
        CommitProviderKeys(name, string.IsNullOrEmpty(key) ? [] : [new(ProviderKeyStore.LegacyKeyId, "Default", key)], ProviderKeyStore.LegacyKeyId);

    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        DesktopProviderInfo provider;
        long revision;
        lock (automationGate)
        {
            provider = GetProvider(name) ?? throw new InvalidOperationException("This provider no longer exists.");
            revision = providerRevisions.GetValueOrDefault(name).Connection;
        }
        ConnectionEdit.Save(this, name, provider, keys, activeId, expectedRevision: revision);
    }
}
