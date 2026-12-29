using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // The same gate protects automation admission and provider mutations. Network I/O
    // never holds it. In-flight generations retain their immutable configuration.
    private readonly record struct ProviderRevision(long Catalog, long Connection)
    {
        public ProviderRevision Next(bool connection) => new(Catalog + 1, connection ? Connection + 1 : Connection);
    }
    private readonly Dictionary<string, ProviderRevision> providerRevisions = new(StringComparer.Ordinal);
    private readonly ProviderBindings bindings = new();
    public OpenAiChatConfiguration? ActiveConfiguration
    {
        get { lock (automationGate) return Volatile.Read(ref exiting) == 0 ? bindings.Active : null; }
    }

    private static void PruneModels(JsonObject root, DesktopProviderInfo provider)
    {
        var models = ProviderCatalogSnapshot.ModelIds(root, provider);
        if (root["enabledModels"] is JsonArray enabled)
            for (int i = enabled.Count - 1; i >= 0; i--)
                if (enabled[i] is JsonValue item && DesktopModelReference.TryParse(item.GetValue<string>(), out var reference)
                    && reference.Provider == provider.Name && !models.Contains(reference.Model))
                    enabled.RemoveAt(i);
        if (Text(root, "activeProvider") == provider.Name && !models.Contains(Text(root, "activeModel") ?? ""))
            ClearSelection(root);
    }

    private static void ClearSelection(JsonObject root)
    {
        root.Remove("activeProvider");
        root.Remove("activeModel");
    }

    private static bool Enabled(JsonObject root, DesktopModelReference reference) =>
        root["enabledModels"] is JsonArray entries &&
        entries.OfType<JsonValue>().Any(item => item.GetValue<string>() == reference.Prefixed);

    private ProviderCatalogSnapshot Catalog(JsonObject root) =>
        new(root, Providers(root), name => ActiveKey(root, name), BindAccount);

    public void SelectProviderModel(DesktopModelReference reference)
    {
        lock (automationGate)
        {
            var configuration = Catalog(ProviderRoot()).Resolve(reference)
                ?? throw new InvalidOperationException("Configure the provider and enable this model first.");
            Settings.Update(root =>
            {
                root["activeProvider"] = reference.Provider;
                root["activeModel"] = reference.Model;
            });
            bindings.Activate(reference.Provider, configuration);
        }
    }

    private void ProviderEdited(string? previous, string? name, bool connection = true)
    {
        if (previous is not null && previous != name)
        {
            providerRevisions[previous] = providerRevisions.GetValueOrDefault(previous).Next(connection);
            bindings.Move(previous, name);
        }
        if (name is not null) providerRevisions[name] = providerRevisions.GetValueOrDefault(name).Next(connection);
        RefreshProviderBindings();
    }

    public void RefreshProviderBindings()
    {
        lock (automationGate)
        {
            try
            {
                var root = ProviderRoot();
                bindings.Refresh(Catalog(root), Text(root, "activeProvider"), Text(root, "activeModel"));
            }
            catch
            {
                // A damaged settings document cannot authorize another catalog request.
                bindings.RevokeCatalog();
                throw;
            }
        }
    }

    public async Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, HttpClient client,
        CancellationToken cancellationToken = default)
    {
        DesktopProviderInfo provider;
        string? key = null;
        ProviderRevision revision;
        AccountBinding? binding = null;
        lock (automationGate)
        {
            if (Volatile.Read(ref exiting) != 0) return new(null, "The request was canceled.");
            var root = ProviderRoot();
            var current = Providers(root).FirstOrDefault(p => p.Name == name);
            if (current is null) return new(null, "Provider no longer exists.");
            provider = current;
            if (provider.IsAccountProvider)
            {
                binding = BindAccount(name);
                if (binding is null) return new(null, "Provider is not configured.");
            }
            else
            {
                key = ActiveKey(root, name);
                if (!provider.IsUrlConfigured && string.IsNullOrEmpty(key)) return new(null, "Provider is not configured.");
            }
            revision = providerRevisions.GetValueOrDefault(name);
        }
        var outcome = binding is not null
            ? await DesktopModelSync.FetchAccountAsync(
                provider,
                binding.ResolveHeadersAsync,
                binding.ReauthorizeAsync,
                client,
                cancellationToken)
            : await DesktopModelSync.FetchAsync(provider, key, client, cancellationToken);
        if (outcome.Models is not { } models) return outcome;
        lock (automationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref exiting) != 0) return new(null, "The request was canceled.");
            var root = ProviderRoot();
            if (revision != providerRevisions.GetValueOrDefault(name) || !ConnectionEdit.Matches(root, provider) ||
                (binding is not null ? !binding.Current : ActiveKey(root, name) != key))
                return new(null, "Provider changed during sync. Please sync again.");
            SetFetchedModels(name, models, outcome.Capacities);
            return outcome;
        }
    }
}
