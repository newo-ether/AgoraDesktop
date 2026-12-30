using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Global model settings and editor snapshots. Conversation selection and
// model-list network requests have their own admission boundaries.
internal sealed class ModelCatalogOperations : IModelSettings
{
    private readonly ProviderPublication state;
    private readonly ProviderConnections connections;
    internal ModelSynchronization Sync { get; }

    internal ModelCatalogOperations(ProviderPublication state, ProviderConnections connections, HttpClient http)
    {
        this.state = state;
        this.connections = connections;
        Sync = new(state, http);
    }

    internal int? CompactInputCapacity(OpenAiChatConfiguration config)
    {
        if (config.CatalogProvider is null) return null;
        var root = state.ReadRoot();
        var current = ProviderCatalogJson.Read(root).FirstOrDefault(candidate => candidate.Name == config.CatalogProvider);
        return current == null ? null : ModelCapacity.AvailableInput(root, current, config);
    }

    public IModelSelection ReadSelection()
    {
        lock (state.Gate) return new ModelSelection(this, state.ReadRoot());
    }

    /// <summary>Display aliases keyed by the "Provider:model" wire format, mirroring the phone's
    /// modelAliases map. Missing or blank entries use the inferred display name.</summary>
    public IReadOnlyDictionary<string, string> ReadModelAliases()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = state.Settings.Read().Element;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("modelAliases", out var saved)
            || saved.ValueKind != JsonValueKind.Object) return aliases;
        foreach (var property in saved.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } text)
                aliases[property.Name] = text;
        return aliases;
    }

    public bool? ModelProviderNameOverride(DesktopModelReference model) =>
        state.ReadRoot()["modelProviderNames"]?[model.Prefixed]?.GetValue<bool>();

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
            var providers = custom || view != null ? ProviderCatalogJson.Read(root) : [];
            var display = alias;
            var show = showProviderName;
            view?.ValidateEdit(root, providers, original, model, ref display, ref show, context, custom);
            ModelCatalogEdit.Apply(root, providers, original, model, display, show, context, custom);
            if (original != model) ProviderCatalogJson.Write(root, providers);
        }

        if (original == model)
        {
            lock (state.Gate) state.Settings.Update(Apply);
            return;
        }

        var affected = new[] { original?.Provider, model?.Provider }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var verify = state.CaptureCatalogOwners(affected);
        state.Keys.ReadPublished(state.Settings, root =>
        {
            lock (state.Gate)
            {
                verify();
                Apply(root);
            }
            return (root, refresh: state.PrepareBindings(root));
        }, (expected, edit) =>
        {
            verify();
            return state.PublishCatalog(expected, edit.root, edit.refresh, affected);
        });
    }

    private static bool Enabled(JsonObject root, DesktopModelReference reference) =>
        root["enabledModels"] is JsonArray entries &&
        entries.OfType<JsonValue>().Any(item => item.GetValue<string>() == reference.Prefixed);

    /// <summary>Models the user enabled, in provider order; drives the default-model picker.</summary>
    public IReadOnlyList<DesktopModelReference> ReadEnabledModels() => ModelCatalogView.ReadEnabled(state.ReadRoot());

    public void SetEnabledModels(IReadOnlyList<DesktopModelReference> references)
    {
        var selected = references.ToArray();
        var enabled = selected.Select(r => r.Prefixed).Distinct(StringComparer.Ordinal).ToArray();
        var verify = state.CaptureCatalogOwners(selected.Concat(ReadEnabledModels()).Select(r => r.Provider));
        state.Keys.ReadPublished(state.Settings, root =>
        {
            var array = new JsonArray();
            foreach (var text in enabled) array.Add(text);
            root["enabledModels"] = array;
            if (ProviderCatalogJson.Text(root, "activeProvider") is { } name && ProviderCatalogJson.Text(root, "activeModel") is { } model
                && !Enabled(root, new(name, model))) ModelCatalogEdit.ClearSelection(root);
            return (root, refresh: state.PrepareBindings(root));
        }, (expected, edit) =>
        {
            verify();
            return state.PublishCatalog(expected, edit.root, edit.refresh);
        });
    }

    public DesktopModelNames ReadModelNames()
    {
        var root = state.ReadRoot();
        return new DesktopModelNames(root, ProviderCatalogJson.Read(root));
    }

    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false) =>
        ReadChatProjection(modelId, webSelector, static (_, state) => state);

    internal T ReadChatProjection<T>(string? modelId, bool webSelector,
        Func<ProviderCatalogSnapshot, ChatModelState, T> project) =>
        state.Keys.ReadPublished(state.Settings, root =>
        {
            var snapshot = state.Catalog(root);
            var chat = snapshot.Chats(modelId, webSelector);
            return (snapshot, state: chat, result: project(snapshot, chat));
        }, (_, value) =>
        {
            if (!value.snapshot.AccountsCurrent) return false;
            if (value.state.Configuration is { } configuration)
                state.Bindings.Track(value.state.Selected!.Reference.Provider, configuration);
            return true;
        }).result;

    // Rows, the default picker and a queued sync all refer to the connections
    // shown when the user acted. Capture identities, never keys or headers.
    private sealed class ModelSelection : ModelCatalogView, IModelSelection
    {
        private readonly ModelCatalogOperations owner;
        private readonly Dictionary<string, (DesktopProviderInfo Provider, ProviderRevision Revision, AccountLogin? Login)> sources;
        internal ModelSelection(ModelCatalogOperations owner, JsonObject root) : base(root, ProviderCatalogJson.Read(root))
        {
            this.owner = owner;
            sources = Providers.DistinctBy(p => p.Name).ToDictionary(p => p.Name,
                p => (p, owner.state.Revision(p.Name), Login(p)), StringComparer.Ordinal);
        }

        private AccountLogin? Login(DesktopProviderInfo provider) =>
            provider.IsAccountProvider ? (owner.state.Accounts.GetAccount(provider.Name) as IAccountSession)?.Login : null;

        internal bool Current(DesktopProviderInfo current) =>
            !owner.state.Stopping && sources.TryGetValue(current.Name, out var source) &&
            owner.state.Revision(current.Name).Connection == source.Revision.Connection &&
            current with { Models = source.Provider.Models } == source.Provider && source.Login == Login(current);

        public IReadOnlyList<string> ConfiguredProviders() =>
            Providers.Where(p => owner.connections.ProviderStatus(p).Configured).Select(p => p.Name).ToArray();

        public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken) =>
            owner.Sync.FetchModelsAsync(name, null, Current, cancellationToken);

        public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName, ModelContextEdit? context) =>
            owner.EditModel(this, model, model, alias, showProviderName, context, custom: false);

        public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model, string? alias = null,
            bool? showProviderName = null, ModelContextEdit? context = null) =>
            owner.EditModel(this, original, model, alias, showProviderName, context, custom: true);

        internal void ValidateEdit(JsonObject root, List<DesktopProviderInfo> providers, DesktopModelReference? original,
            DesktopModelReference? model, ref string? alias, ref bool? show, ModelContextEdit? context, bool custom)
        {
            foreach (var id in new[] { original, model }.OfType<DesktopModelReference>().Distinct())
            {
                var provider = providers.FirstOrDefault(p => p.Name == id.Provider);
                Require(provider != null && Current(provider));
                if (custom) Require(owner.state.Revision(id.Provider) == sources[id.Provider].Revision);
                if (id == original) Require(ProviderCatalogSnapshot.ModelIds(root, provider!).Contains(id.Model));
            }
            if (model == null && original == ReadActive(root) &&
                ReadEnabled(root).FirstOrDefault(id => id != original) is { } fallback)
                Require(Current(root, fallback));
            ValidateDisplay(root, original, model, ref alias, ref show, context);
        }

        private bool Current(JsonObject root, DesktopModelReference model) =>
            ProviderCatalogJson.Read(root).FirstOrDefault(p => p.Name == model.Provider) is { } provider &&
            Current(provider) && ProviderCatalogSnapshot.ModelIds(root, provider).Contains(model.Model);

        public void SelectDefault(DesktopModelReference model)
        {
            Require(Enabled.Contains(model));
            owner.state.Keys.ReadPublished(owner.state.Settings, root =>
            {
                lock (owner.state.Gate)
                    Require(Current(root, model) && ReadActive(root) == Active);
                var catalog = owner.state.Catalog(root);
                var configuration = catalog.Resolve(model)
                    ?? throw new InvalidOperationException("Configure the provider and enable this model first.");
                root["activeProvider"] = model.Provider;
                root["activeModel"] = model.Model;
                return (root, catalog, configuration);
            }, (expected, edit) =>
            {
                Require(Current(edit.root, model) && edit.catalog.AccountsCurrent);
                if (!owner.state.Settings.TryPublish(expected, edit.root)) return false;
                owner.state.Bindings.Activate(model.Provider, edit.configuration);
                return true;
            });
        }

        public ModelToggleResult SetEnabled(DesktopModelReference model, bool enabled) =>
            owner.state.Keys.ReadPublished(owner.state.Settings, root =>
            {
                var active = ReadActive(root);
                if (root["enabledModels"] is not JsonArray items) root["enabledModels"] = items = new JsonArray();
                if (enabled)
                {
                    if (!ModelCatalogOperations.Enabled(root, model)) items.Add(model.Prefixed);
                }
                else
                    for (int i = items.Count - 1; i >= 0; i--)
                        if (items[i] is JsonValue value && value.TryGetValue<string>(out var id) && id == model.Prefixed)
                            items.RemoveAt(i);

                // Preserve the first-entry fallback. Resolve it and all tracked
                // bindings from the same proposed enabled list and credentials.
                var candidate = enabled && active == null ? model
                    : !enabled && active == model ? ReadEnabled(root).FirstOrDefault() : null;
                bool eligible;
                lock (owner.state.Gate)
                {
                    Require(Current(root, model));
                    eligible = candidate != null && Current(root, candidate);
                }
                var catalog = owner.state.Catalog(root);
                bool select = eligible && catalog.Resolve(candidate!) != null;
                if (select)
                {
                    root["activeProvider"] = candidate!.Provider;
                    root["activeModel"] = candidate.Model;
                }
                else if (active != null && !ModelCatalogOperations.Enabled(root, active)) ModelCatalogEdit.ClearSelection(root);
                var result = new ModelToggleResult(select ? candidate : null, candidate != null && !select);
                return (root, result, refresh: owner.state.PrepareBindings(root, catalog));
            }, (expected, edit) =>
            {
                Require(Current(edit.root, model));
                if (edit.result.Selected is { } selected) Require(Current(edit.root, selected));
                return owner.state.PublishCatalog(expected, edit.root, edit.refresh);
            }).result;
    }
}
