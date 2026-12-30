using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ModelSynchronization(ProviderPublication state, HttpClient http) : IProviderModelSync
{
    internal IProviderModelSync? CaptureAccountSync(string name, OAuthAccountState expected)
    {
        lock (state.Gate)
        {
            var binding = state.BindAccount(name);
            return binding != null && ReferenceEquals(state.Accounts.GetAccount(name)?.State, expected)
                ? new AccountSync(this, name, binding) : null;
        }
    }

    private sealed class AccountSync(ModelSynchronization owner, string provider, AccountBinding binding) : IProviderModelSync
    {
        public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken) =>
            name == provider ? owner.FetchModelsAsync(name, null, null, cancellationToken, binding)
                : throw new InvalidOperationException("Failed to submit. Please try again.");
    }

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, HttpClient client,
        CancellationToken cancellationToken = default) => FetchModelsAsync(name, client, null, cancellationToken);

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default) =>
        FetchModelsAsync(name, null, null, cancellationToken);

    internal async Task<DesktopModelFetchResult> FetchModelsAsync(string name, HttpClient? client,
        Func<DesktopProviderInfo, bool>? origin, CancellationToken cancellationToken, AccountBinding? expected = null)
    {
        using var timeout = client == null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        if (timeout != null)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            cancellationToken = timeout.Token;
        }
        client ??= http;
        DesktopProviderInfo provider;
        string? key = null;
        ProviderRevision revision;
        AccountBinding? binding = null;
        lock (state.Gate)
        {
            if (state.Stopping) return new(null, "The request was canceled.");
            var root = state.ReadRoot();
            var current = ProviderCatalogJson.Read(root).FirstOrDefault(p => p.Name == name);
            if (current is null) return new(null, "Provider no longer exists.");
            if ((expected != null && !current.IsAccountProvider) || (origin != null && !origin(current)))
                return new(null, "Provider changed during sync. Please sync again.");
            provider = current;
            if (provider.IsAccountProvider)
            {
                binding = expected ?? state.BindAccount(name);
                if (binding is not { Current: true })
                    return new(null, "Provider is not configured.");
            }
            revision = state.Revision(name);
        }
        bool CurrentConnection(JsonObject root) => revision == state.Revision(name) &&
            ConnectionEdit.Matches(root, provider);
        if (binding == null)
        {
            key = state.GetProviderKey(name);
            lock (state.Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (state.Stopping) return new(null, "The request was canceled.");
                if (!CurrentConnection(state.ReadRoot())) return new(null, "Provider changed during sync. Please sync again.");
                if (!provider.IsUrlConfigured && string.IsNullOrEmpty(key)) return new(null, "Provider is not configured.");
            }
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
        cancellationToken.ThrowIfCancellationRequested();
        if (state.Stopping) return new(null, "The request was canceled.");
        bool Current(JsonObject root, string? currentKey)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !state.Stopping && CurrentConnection(root) &&
                (binding != null ? binding.Current : currentKey == key);
        }
        if (TrySetFetchedModels(name, models, outcome.Capacities, binding == null, Current)) return outcome;
        return new(null, state.Stopping
            ? "The request was canceled." : "Provider changed during sync. Please sync again.");
    }

    /// <summary>Per-provider model lists captured by "Sync from All Providers". Desktop-only: the
    /// portable archive never carries fetchedModels, so it stays out of phone round trips.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetchedModels() => ModelCatalogView.ReadFetched(state.ReadRoot());

    public void SetFetchedModels(string provider, IReadOnlyList<string> models) =>
        TrySetFetchedModels(provider, models, null);

    private bool TrySetFetchedModels(string provider, IReadOnlyList<string> models,
        IReadOnlyDictionary<string, ModelCapacity>? capacities, bool checkKey = false,
        Func<JsonObject, string?, bool>? stillCurrent = null)
    {
        var verify = stillCurrent == null ? state.CaptureCatalogOwners([provider]) : null;
        bool committed = false;
        var fetched = models.Distinct(StringComparer.Ordinal).ToArray();
        state.Keys.ReadPublished(state.Settings, root =>
        {
            if (root["fetchedModels"] is not JsonObject map) root["fetchedModels"] = map = new JsonObject();
            if (fetched.Length == 0) map.Remove(provider);
            else
            {
                var array = new JsonArray();
                foreach (var model in fetched) array.Add(model);
                map[provider] = array;
            }
            (root["fetchedModelLimits"] as JsonObject)?.Remove(provider);
            if (ProviderCatalogJson.Read(root).FirstOrDefault(p => p.Name == provider) is { } current)
            {
                if (capacities != null)
                {
                    if (root["fetchedModelLimits"] is not JsonObject limits)
                        root["fetchedModelLimits"] = limits = new JsonObject();
                    limits[provider] = new JsonObject
                    {
                        ["source"] = ModelCapacity.Source(current),
                        ["models"] = System.Text.Json.JsonSerializer.SerializeToNode(capacities)
                    };
                }
                ProviderConnections.PruneModels(root, current);
            }
            var catalog = state.Catalog(root);
            string? key = checkKey ? catalog.ReadKey(provider) : null;
            return (root, key, refresh: state.PrepareBindings(root, catalog));
        }, (expected, edit) =>
        {
            verify?.Invoke();
            if (stillCurrent != null && !stillCurrent(edit.root, edit.key)) return true;
            committed = state.PublishCatalog(expected, edit.root, edit.refresh, provider);
            return committed;
        });
        return committed;
    }
}
