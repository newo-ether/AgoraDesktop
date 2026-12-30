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

    public DesktopModelNames ReadModelNames()
    {
        var root = ProviderRoot();
        return new DesktopModelNames(root, Providers(root));
    }

    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false) =>
        ReadChatProjection(modelId, webSelector, static (_, state) => state);

    private T ReadChatProjection<T>(string? modelId, bool webSelector,
        Func<ProviderCatalogSnapshot, ChatModelState, T> project) =>
        providerKeys.ReadPublished(Settings, root =>
        {
            var snapshot = Catalog(root);
            var state = snapshot.Chats(modelId, webSelector);
            return (snapshot, state, result: project(snapshot, state));
        }, (_, value) =>
        {
            if (!value.snapshot.AccountsCurrent) return false;
            if (value.state.Configuration is { } configuration)
                bindings.Track(value.state.Selected!.Reference.Provider, configuration);
            return true;
        }).result;

    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        ChangeConversationModelAsync(conversation, model, selecting: true, _ => () =>
        {
            Store.SetConversationModel(conversation.Id, conversation.ModelId, model.Prefixed,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        });

    // Resolve the system credential and tool inventory off the UI thread and
    // outside the mailbox. Only the conditional store mutation and binding
    // publication run in the mailbox. A failed compare has no effects to undo.
    private async Task ChangeConversationModelAsync(StoredConversation conversation, DesktopModelReference model,
        bool selecting, Func<OpenAiChatConfiguration, Func<bool>> prepare,
        CancellationToken token = default, Action? checkOwner = null)
    {
        var mailbox = Host.OpenConversation(conversation.Id);
        long connection;
        AccountBinding? account;
        lock (automationGate)
        {
            connection = providerRevisions.GetValueOrDefault(model.Provider).Connection;
            account = BindAccount(model.Provider);
        }

        static InvalidOperationException Changed() => new("This model is no longer available.");
        void CheckConnection()
        {
            if (Volatile.Read(ref exiting) != 0 ||
                providerRevisions.GetValueOrDefault(model.Provider).Connection != connection ||
                account?.Current == false) throw Changed();
        }

        // A conflicting settings change may require rebuilding a tool patch.
        // Reuse a key only within this invocation, for the same published
        // provider and key selection. An explicit refresh retires it too.
        DesktopProviderInfo? source = null;
        (object? Publication, JsonNode? Keys, string? Key) credential = default;
        while (true)
        {
            var prepared = await Task.Run(() =>
            {
                checkOwner?.Invoke();
                object publication;
                lock (automationGate)
                {
                    CheckConnection();
                    publication = providerKeys.Publication;
                }
                var document = Settings.Read();
                var root = JsonNode.Parse(document.Json)!.AsObject();
                var providers = Providers(root);
                var current = providers.FirstOrDefault(p => p.Name == model.Provider) ?? throw Changed();
                source ??= current;
                if (current with { Models = source.Models } != source) throw Changed();
                var keys = (root["providerKeys"] as JsonObject)?[model.Provider];
                if (credential.Publication != null && !JsonNode.DeepEquals(keys, credential.Keys)) throw Changed();
                string? Key(string provider)
                {
                    if (credential.Publication != publication)
                        credential = (publication, keys, ActiveKey(root, provider));
                    return credential.Key;
                }
                var catalog = new ProviderCatalogSnapshot(root, providers, Key, BindAccount);
                var config = catalog.Resolve(model, qualified: true) ?? throw Changed();
                if (config.AccountTransport != null && account == null) throw Changed();
                var selection = selecting ? new TaskProviderMap(root).Select(model.Prefixed) : default;
                var commit = prepare(config);
                // Observe any file replacement during a keyring prompt. The
                // mailbox checks only the in-memory document identity.
                _ = Settings.Read();
                checkOwner?.Invoke();
                return (document, config, selection, commit, publication);
            }, token).ConfigureAwait(false);

            if (await mailbox.InvokeAsync(() =>
            {
                lock (automationGate)
                {
                    token.ThrowIfCancellationRequested();
                    CheckConnection();
                    if (prepared.publication != providerKeys.Publication ||
                        !Settings.IsCurrent(prepared.document) || !prepared.commit()) return false;
                    if (selecting) bindings.Select(conversation.Id, prepared.selection, prepared.config);
                    return true;
                }
            }, token).ConfigureAwait(false)) return;
        }
    }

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
