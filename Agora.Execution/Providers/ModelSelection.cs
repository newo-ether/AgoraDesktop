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

        public void SelectDefault(DesktopModelReference model) => SelectDefault(owner, model, this);

        internal static void SelectDefault(DesktopRuntime owner, DesktopModelReference model, ModelSelection? origin)
        {
            lock (owner.automationGate)
            {
                var root = owner.ProviderRoot();
                if (origin != null)
                    Require(origin.Enabled.Contains(model) && origin.Current(root, model) && ReadActive(root) == origin.Active);
                var configuration = owner.Catalog(root).Resolve(model)
                    ?? throw new InvalidOperationException("Configure the provider and enable this model first.");
                owner.Settings.Update(latest =>
                {
                    if (origin != null)
                        Require(origin.Current(latest, model) && ReadActive(latest) == origin.Active && DesktopRuntime.Enabled(latest, model));
                    latest["activeProvider"] = model.Provider;
                    latest["activeModel"] = model.Model;
                });
                owner.bindings.Activate(model.Provider, configuration);
            }
        }

        public ModelToggleResult SetEnabled(DesktopModelReference model, bool enabled)
        {
            lock (owner.automationGate)
            {
                var root = owner.ProviderRoot();
                Require(Current(root, model));
                var active = ReadActive(root);
                var before = root["enabledModels"]?.DeepClone();
                if (root["enabledModels"] is not JsonArray items) root["enabledModels"] = items = new JsonArray();
                if (enabled)
                {
                    if (!DesktopRuntime.Enabled(root, model)) items.Add(model.Prefixed);
                }
                else
                    for (int i = items.Count - 1; i >= 0; i--)
                        if (items[i] is JsonValue value && value.TryGetValue<string>(out var id) && id == model.Prefixed)
                            items.RemoveAt(i);

                // Preserve first-entry fallback. An unconfigured model may be
                // enabled but cannot become the default. Never read a system
                // credential while holding the settings writer lock.
                var candidate = enabled && active == null ? model
                    : !enabled && active == model ? ReadEnabled(root).FirstOrDefault() : null;
                bool select = candidate != null && Current(root, candidate) && owner.Catalog(root).Resolve(candidate) != null;
                owner.Settings.Update(latest =>
                {
                    Require(Current(latest, model) && ReadActive(latest) == active &&
                        JsonNode.DeepEquals(before, latest["enabledModels"]));
                    latest["enabledModels"] = items.DeepClone();
                    if (select)
                    {
                        Require(Current(latest, candidate!));
                        latest["activeProvider"] = candidate!.Provider;
                        latest["activeModel"] = candidate.Model;
                    }
                    else if (active != null && !DesktopRuntime.Enabled(latest, active)) ModelCatalogEdit.ClearSelection(latest);
                });
                owner.RefreshProviderBindings();
                return new(select ? candidate : null, candidate != null && !select);
            }
        }
    }
}
