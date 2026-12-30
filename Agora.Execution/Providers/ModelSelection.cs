using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // Rows, the default picker and a queued sync all refer to the connections
    // shown when the user acted. Capture identities, never keys or headers.
    private sealed class ModelSelection : ModelCatalogView, IModelSelection
    {
        private readonly DesktopRuntime owner;
        private readonly Dictionary<string, (DesktopProviderInfo Provider, ProviderRevision Revision, AccountLogin? Login)> sources;
        internal ModelSelection(DesktopRuntime owner, JsonObject root) : base(root, DesktopRuntime.Providers(root))
        {
            this.owner = owner;
            sources = Providers.DistinctBy(p => p.Name).ToDictionary(p => p.Name,
                p => (p, owner.providerRevisions.GetValueOrDefault(p.Name), Login(p)), StringComparer.Ordinal);
        }

        private AccountLogin? Login(DesktopProviderInfo provider) =>
            provider.IsAccountProvider ? (owner.GetAccount(provider.Name) as IAccountSession)?.Login : null;

        internal bool Current(DesktopProviderInfo current) =>
            Volatile.Read(ref owner.exiting) == 0 && sources.TryGetValue(current.Name, out var source) &&
            owner.providerRevisions.GetValueOrDefault(current.Name).Connection == source.Revision.Connection &&
            current with { Models = source.Provider.Models } == source.Provider && source.Login == Login(current);

        public IReadOnlyList<string> ConfiguredProviders() =>
            Providers.Where(p => owner.ProviderStatus(p).Configured).Select(p => p.Name).ToArray();

        public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken) =>
            owner.FetchModelsAsync(name, null, this, cancellationToken);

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
                if (custom) Require(owner.providerRevisions.GetValueOrDefault(id.Provider) == sources[id.Provider].Revision);
                if (id == original) Require(ProviderCatalogSnapshot.ModelIds(root, provider!).Contains(id.Model));
            }
            if (model == null && original == ReadActive(root) &&
                ReadEnabled(root).FirstOrDefault(id => id != original) is { } fallback)
                Require(Current(root, fallback));
            ValidateDisplay(root, original, model, ref alias, ref show, context);
        }

        private bool Current(JsonObject root, DesktopModelReference model) =>
            DesktopRuntime.Providers(root).FirstOrDefault(p => p.Name == model.Provider) is { } provider &&
            Current(provider) && ProviderCatalogSnapshot.ModelIds(root, provider).Contains(model.Model);

        public void SelectDefault(DesktopModelReference model)
        {
            Require(Enabled.Contains(model));
            owner.providerKeys.ReadPublished(owner.Settings, root =>
            {
                lock (owner.automationGate)
                    Require(Current(root, model) && ReadActive(root) == Active);
                var catalog = owner.Catalog(root);
                var configuration = catalog.Resolve(model)
                    ?? throw new InvalidOperationException("Configure the provider and enable this model first.");
                root["activeProvider"] = model.Provider;
                root["activeModel"] = model.Model;
                return (root, catalog, configuration);
            }, (expected, edit) =>
            {
                Require(Current(edit.root, model) && edit.catalog.AccountsCurrent);
                if (!owner.Settings.TryPublish(expected, edit.root)) return false;
                owner.bindings.Activate(model.Provider, edit.configuration);
                return true;
            });
        }

        public ModelToggleResult SetEnabled(DesktopModelReference model, bool enabled) =>
            owner.providerKeys.ReadPublished(owner.Settings, root =>
            {
                var active = ReadActive(root);
                if (root["enabledModels"] is not JsonArray items) root["enabledModels"] = items = new JsonArray();
                if (enabled)
                {
                    if (!DesktopRuntime.Enabled(root, model)) items.Add(model.Prefixed);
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
                lock (owner.automationGate)
                {
                    Require(Current(root, model));
                    eligible = candidate != null && Current(root, candidate);
                }
                var catalog = owner.Catalog(root);
                bool select = eligible && catalog.Resolve(candidate!) != null;
                if (select)
                {
                    root["activeProvider"] = candidate!.Provider;
                    root["activeModel"] = candidate.Model;
                }
                else if (active != null && !DesktopRuntime.Enabled(root, active)) ModelCatalogEdit.ClearSelection(root);
                var result = new ModelToggleResult(select ? candidate : null, candidate != null && !select);
                return (root, result, refresh: owner.PrepareBindings(root, catalog));
            }, (expected, edit) =>
            {
                Require(Current(edit.root, model));
                if (edit.result.Selected is { } selected) Require(Current(edit.root, selected));
                return owner.PublishCatalog(expected, edit.root, edit.refresh);
            }).result;
    }
}
