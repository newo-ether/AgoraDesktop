using System.Text.Json.Nodes;
using Agora.Storage;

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
            ModelCatalogEdit.ClearSelection(root);
    }

    private static bool Enabled(JsonObject root, DesktopModelReference reference) =>
        root["enabledModels"] is JsonArray entries &&
        entries.OfType<JsonValue>().Any(item => item.GetValue<string>() == reference.Prefixed);

    private ProviderCatalogSnapshot Catalog(JsonObject root) =>
        new(root, Providers(root), name => ActiveKey(root, name), BindAccount);

    public void SelectProviderModel(DesktopModelReference reference) =>
        ((IModelSettings)this).ReadSelection().SelectDefault(reference);

    // Prepare against the proposed catalog, without changing live slots or
    // their credential owners. Only the validated publication advances them.
    private ProviderBindings.PreparedRefresh PrepareProviderEdit(JsonObject root, string? previous, string? name,
        Func<string, string?> key, bool connection = true, bool cancelAccount = false)
    {
        var catalog = new ProviderCatalogSnapshot(root, Providers(root), key, BindAccount, connection ? name : null);
        var apply = bindings.PrepareRefresh(catalog, Text(root, "activeProvider"), Text(root, "activeModel"),
            automationGate, previous, name);
        return commit =>
        {
            if (!apply(commit)) return false;
            if (previous is not null && previous != name)
                providerRevisions[previous] = providerRevisions.GetValueOrDefault(previous).Next(connection);
            if (name is not null) providerRevisions[name] = providerRevisions.GetValueOrDefault(name).Next(connection);
            if (cancelAccount) CancelAccountAction(previous!);
            return true;
        };
    }

    // Bulk replacements also have callers without a retained settings page.
    // An optimistic retry may merge another preference, never a new connection.
    private Action CaptureCatalogOwners(IEnumerable<string> providers)
    {
        var names = providers.Distinct(StringComparer.Ordinal).ToArray();
        (ProviderRevision, AccountLogin?) Identity(string name) =>
            (providerRevisions.GetValueOrDefault(name), (GetAccount(name) as IAccountSession)?.Login);
        lock (automationGate)
        {
            var owners = names.ToDictionary(name => name, Identity, StringComparer.Ordinal);
            return () =>
            {
                if (Volatile.Read(ref exiting) != 0 || owners.Any(pair => Identity(pair.Key) != pair.Value))
                    throw new InvalidOperationException("Failed to submit. Please try again.");
            };
        }
    }

    private ProviderBindings.PreparedRefresh PrepareBindings(JsonObject root, ProviderCatalogSnapshot? catalog = null) =>
        bindings.PrepareRefresh(catalog ?? Catalog(root), Text(root, "activeProvider"), Text(root, "activeModel"), automationGate);

    // The vault lookup is finished. Only validated bindings can commit the
    // same settings document. A failed write leaves all current slots intact.
    private bool PublishCatalog(JsonObjectPayload expected, JsonObject root, ProviderBindings.PreparedRefresh refresh,
        params ReadOnlySpan<string> changedProviders)
    {
        if (!refresh(() => Settings.TryPublish(expected, root))) return false;
        foreach (var provider in changedProviders)
            providerRevisions[provider] = providerRevisions.GetValueOrDefault(provider).Next(connection: false);
        providerKeys.RetireReads();
        return true;
    }

    public void RefreshProviderBindings() =>
        providerKeys.ReadPublished(Settings,
            root => PrepareBindings(root),
            (_, apply) =>
            {
                if (!apply()) return false;
                providerKeys.RetireReads();
                return true;
            }, () =>
            {
                bindings.RevokeCatalog();
                providerKeys.RetireReads();
            });

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, HttpClient client,
        CancellationToken cancellationToken = default) => FetchModelsAsync(name, client, null, cancellationToken);

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default) =>
        FetchModelsAsync(name, null, null, cancellationToken);

    private async Task<DesktopModelFetchResult> FetchModelsAsync(string name, HttpClient? client,
        ModelSelection? origin, CancellationToken cancellationToken, AccountBinding? expected = null)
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
        lock (automationGate)
        {
            if (Volatile.Read(ref exiting) != 0) return new(null, "The request was canceled.");
            var root = ProviderRoot();
            var current = Providers(root).FirstOrDefault(p => p.Name == name);
            if (current is null) return new(null, "Provider no longer exists.");
            if ((expected != null && !current.IsAccountProvider) || (origin != null && !origin.Current(current)))
                return new(null, "Provider changed during sync. Please sync again.");
            provider = current;
            if (provider.IsAccountProvider)
            {
                binding = expected ?? BindAccount(name);
                if (binding is not { Current: true })
                    return new(null, "Provider is not configured.");
            }
            revision = providerRevisions.GetValueOrDefault(name);
        }
        bool CurrentConnection(JsonObject root) => revision == providerRevisions.GetValueOrDefault(name) &&
            ConnectionEdit.Matches(root, provider);
        if (binding == null)
        {
            key = GetProviderKey(name);
            lock (automationGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref exiting) != 0) return new(null, "The request was canceled.");
                if (!CurrentConnection(ProviderRoot())) return new(null, "Provider changed during sync. Please sync again.");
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
        if (Volatile.Read(ref exiting) != 0) return new(null, "The request was canceled.");
        bool Current(JsonObject root, string? currentKey)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Volatile.Read(ref exiting) == 0 && CurrentConnection(root) &&
                (binding != null ? binding.Current : currentKey == key);
        }
        if (TrySetFetchedModels(name, models, outcome.Capacities, binding == null, Current)) return outcome;
        return new(null, Volatile.Read(ref exiting) != 0
            ? "The request was canceled." : "Provider changed during sync. Please sync again.");
    }
}
