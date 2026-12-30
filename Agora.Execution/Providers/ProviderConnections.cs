using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ProviderConnections(ProviderPublication state) : IProviderCatalogEditor
{
    public IReadOnlyList<DesktopProviderPreset> ReadProviderPresets() => DesktopProviderCatalog.ReadCatalog(
        NativeSettingsArchive.Capture(JsonNode.Parse(state.Settings.Read().Json)!.AsObject()).Values);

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
    public IReadOnlyList<DesktopProviderInfo> ReadProviders() => ProviderCatalogJson.Read(state.ReadRoot());

    public DesktopProviderInfo? GetProvider(string name) => ReadProviders().FirstOrDefault(p => p.Name == name);

    public ProviderAvailability ProviderStatus(DesktopProviderInfo provider)
    {
        try
        {
            if (provider.IsAccountProvider && state.Accounts.GetAccount(provider.Name) is { } account)
            {
                var status = account.State;
                return status.SignedIn && account.SignedIn ? new(ProviderState.SignedIn, status.Account) : new(ProviderState.NotSignedIn);
            }
            if (string.IsNullOrWhiteSpace(provider.BaseUrl)) return new(ProviderState.NotConfigured);
            if (provider.IsUrlConfigured) return new(ProviderState.Address, provider.BaseUrl.Trim());
            return state.GetProviderKey(provider.Name) is { Length: > 0 } ? new(ProviderState.ApiKey) : new(ProviderState.NotConfigured);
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
        lock (state.Gate)
        {
            before = state.ReadRoot();
            source = ProviderCatalogJson.Read(before).FirstOrDefault(item => item.Name == name);
            provider = change(source);
            if (provider == null) return;
            revision = state.Revision(name);
        }
        var connection = source == null || source with { Models = provider.Models } != provider;
        state.Keys.Commit(state.Settings, before, name, name, null, null, root =>
        {
            var providers = ProviderCatalogJson.Read(root);
            int index = providers.FindIndex(p => p.Name == name);
            SettingsDeletion.Require(revision == state.Revision(name) &&
                (source == null ? index < 0 : index >= 0 && ConnectionEdit.Matches(root, source) &&
                    providers[index].Models.SequenceEqual(source.Models)));
            ProviderCatalogJson.Validate(providers, provider, index);
            if (index < 0) providers.Add(provider);
            else providers[index] = provider with { PromptCacheEnabled = providers[index].PromptCacheEnabled };
            ProviderCatalogJson.Write(root, providers);
            if (prune) PruneModels(root, provider);
        }, (root, key) => state.PrepareProviderEdit(root, name, name, key, connection));
    }

    public void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        ConnectionEdit.Save(state, previous, provider, keys, activeId);
    }

    public void RenameProvider(string oldName, string newName)
    {
        DesktopProviderInfo source;
        long revision;
        lock (state.Gate)
        {
            if (oldName == newName || GetProvider(oldName) is not { } provider) return;
            source = provider;
            revision = state.Revision(oldName).Connection;
        }
        var (keys, active) = state.ReadProviderKeyState(oldName);
        ConnectionEdit.Save(state, oldName, source with { Name = newName }, keys, active, expectedRevision: revision);
    }

    public SettingsDeletion PrepareDeletion(DesktopProviderInfo expected)
    {
        lock (state.Gate)
        {
            string name = expected.Name;
            expected = expected with { Models = expected.Models.ToArray() };
            var revision = state.Revision(name);
            var account = state.Accounts.GetAccount(name) as IAccountSession;
            var login = account?.Login;
            bool Current() => state.Revision(name) == revision &&
                ReferenceEquals(state.Accounts.GetAccount(name), account) && account?.Login == login;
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
            state.Accounts.CancelAccountAction(name);
        JsonObject before;
        DesktopProviderInfo? source;
        long revision;
        bool Confirmed(DesktopProviderInfo? item) => expected == null || current!() && item != null &&
            item with { Models = expected.Models } == expected && item.Models.SequenceEqual(expected.Models);
        lock (state.Gate)
        {
            before = state.ReadRoot();
            source = ProviderCatalogJson.Read(before).FirstOrDefault(item => item.Name == name);
            revision = state.Revision(name).Connection;
            if (expected == null && source == null) return;
            SettingsDeletion.Require(Confirmed(source));
        }
        state.Keys.Commit(state.Settings, before, name, null, [], null, root =>
        {
            var providers = ProviderCatalogJson.Read(root);
            SettingsDeletion.Require(state.Revision(name).Connection == revision &&
                ConnectionEdit.Matches(root, source!) && Confirmed(providers.FirstOrDefault(p => p.Name == name)));
            providers.RemoveAll(p => p.Name == name);
            ProviderCatalogJson.Write(root, providers);
            MoveReferences(root, name, null);
        }, (root, key) => state.PrepareProviderEdit(root, name, null, key, cancelAccount: expected?.IsAccountProvider == true),
            () => SettingsDeletion.Require(current?.Invoke() != false));
    }

    internal static void MoveReferences(JsonObject root, string oldName, string? name)
    {
        TaskProviderMap.Move(root, oldName, name);
        ModelCatalogEdit.MoveProvider(root, oldName, name);
    }

    /// <summary>Writes the catalog back in the given name order; any provider not mentioned keeps its
    /// position after the ordered ones.</summary>
    public void ReorderProviders(IReadOnlyList<string> order)
    {
        lock (state.Gate)
        {
            var current = ReadProviders();
            var byName = current.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var reordered = new List<DesktopProviderInfo>();
            foreach (var name in order)
                if (byName.Remove(name, out var provider)) reordered.Add(provider);
            reordered.AddRange(current.Where(p => byName.ContainsKey(p.Name)));
            state.Settings.Update(root => ProviderCatalogJson.Write(root, reordered));
        }
    }

    public void SetProviderModels(string name, IReadOnlyList<string> models) =>
        EditProvider(name, provider => provider == null ? null : provider with { Models = models });

    public void SetProviderKey(string name, string? key) =>
        CommitProviderKeys(name, string.IsNullOrEmpty(key) ? [] : [new(ProviderKeyStore.LegacyKeyId, "Default", key)], ProviderKeyStore.LegacyKeyId);

    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        DesktopProviderInfo provider;
        long revision;
        lock (state.Gate)
        {
            provider = GetProvider(name) ?? throw new InvalidOperationException("This provider no longer exists.");
            revision = state.Revision(name).Connection;
        }
        ConnectionEdit.Save(state, name, provider, keys, activeId, expectedRevision: revision);
    }

    public IProviderConnectionEdit? BeginConnectionEdit(DesktopProviderInfo? source, DesktopProviderOption? builtIn)
    {
        return state.Keys.ReadPublished(state.Settings, root =>
        {
            if (source != null)
            {
                if (builtIn != null || source.IsAccountProvider || !ConnectionEdit.Matches(root, source)) return null;
            }
            else if (builtIn != null && (DesktopProviderCatalog.IsAccountProvider(builtIn.Name) ||
                !ReadBuiltInProviderOptions().Contains(builtIn) || ProviderCatalogJson.Read(root).Any(p => p.Name == builtIn.Name))) return null;
            return new ConnectionEdit(state, root, source, builtIn);
        });
    }

    public void EnsureBuiltInProviderListed(string providerName)
    {
        var option = DesktopProviderCatalog.ConfigurableBuiltIns
            .FirstOrDefault(item => string.Equals(item.Name, providerName, StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(option.Name))
            EditProvider(providerName, current => current == null
                ? new DesktopProviderInfo(option.Name, option.Protocol, option.BaseUrl, true, []) : null, prune: false);
    }

    internal static void PruneModels(JsonObject root, DesktopProviderInfo provider)
    {
        var models = ProviderCatalogSnapshot.ModelIds(root, provider);
        if (root["enabledModels"] is JsonArray enabled)
            for (int i = enabled.Count - 1; i >= 0; i--)
                if (enabled[i] is JsonValue item && DesktopModelReference.TryParse(item.GetValue<string>(), out var reference)
                    && reference.Provider == provider.Name && !models.Contains(reference.Model))
                    enabled.RemoveAt(i);
        if (ProviderCatalogJson.Text(root, "activeProvider") == provider.Name && !models.Contains(ProviderCatalogJson.Text(root, "activeModel") ?? ""))
            ModelCatalogEdit.ClearSelection(root);
    }
}
