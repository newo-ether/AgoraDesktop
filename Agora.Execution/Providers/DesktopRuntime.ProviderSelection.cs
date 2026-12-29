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
    private readonly Dictionary<string, string?> catalogOwners = new(StringComparer.Ordinal);
    public OpenAiChatConfiguration? ActiveConfiguration { get; private set; }

    private static HashSet<string> ModelIds(JsonObject root, DesktopProviderInfo provider)
    {
        var ids = provider.Models.ToHashSet(StringComparer.Ordinal);
        if ((root["fetchedModels"] as JsonObject)?[provider.Name] is JsonArray fetched)
            foreach (var model in fetched.OfType<JsonValue>()) ids.Add(model.GetValue<string>());
        return ids;
    }

    private static void PruneModels(JsonObject root, DesktopProviderInfo provider)
    {
        var models = ModelIds(root, provider);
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

    private OpenAiChatConfiguration? Resolve(JsonObject root, DesktopModelReference reference, bool qualified = false)
    {
        var provider = Providers(root).FirstOrDefault(p => p.Name == reference.Provider);
        if (provider is null || !Enabled(root, reference) || !ModelIds(root, provider).Contains(reference.Model)) return null;
        if (provider.IsAccountProvider)
        {
            var binding = BindAccount(provider.Name);
            if (binding is null) return null;
            bool isChatGpt = string.Equals(provider.Name, ChatGptAccount.ProviderDisplayName, StringComparison.Ordinal);
            var protocol = isChatGpt ? Agora.Providers.ProviderProtocol.OpenAiResponses : Agora.Providers.ProviderProtocol.OpenAiChat;
            bool isOpenCode = provider.Name == OpenCodeAccount.ProviderDisplayName;
            string baseUrl = isOpenCode ? OpenCodeAccount.GoBaseUrl : string.IsNullOrWhiteSpace(provider.BaseUrl)
                ? (isChatGpt ? "https://api.openai.com/v1" : "https://api.deepseek.com")
                : provider.BaseUrl;
            var accountEndpoint = DesktopProviderCatalog.BuildEndpoint(baseUrl, reference.Model, protocol);
            return new(accountEndpoint, qualified ? reference.Prefixed : reference.Model, bearerToken: null, protocol: protocol, apiModel: reference.Model)
            {
                CatalogProvider = reference.Provider,
                AccountTransport = new AccountTransportOptions(
                    binding.ResolveHeadersAsync,
                    binding.ReauthorizeAsync,
                    IsChatGptAccount: isChatGpt,
                    RetryRateLimit: !isChatGpt,
                    IsOpenCodeAccount: isOpenCode)
            };
        }
        var key = ActiveKey(root, provider.Name);
        if (!provider.IsUrlConfigured && string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(provider.BaseUrl)) return null;
        var endpoint = DesktopProviderCatalog.BuildEndpoint(provider.BaseUrl, reference.Model, provider.Protocol);
        return new(endpoint, qualified ? reference.Prefixed : reference.Model, key, protocol: provider.Protocol, apiModel: reference.Model)
        {
            CatalogProvider = reference.Provider,
            PromptCache = DesktopProviderCatalog.PromptCacheFor(provider.Name, provider.BuiltIn, provider.PromptCacheEnabled)
        };
    }

    public void SelectProviderModel(DesktopModelReference reference)
    {
        lock (automationGate)
        {
            var configuration = Resolve(ProviderRoot(), reference)
                ?? throw new InvalidOperationException("Configure the provider and enable this model first.");
            Settings.Update(root =>
            {
                root["activeProvider"] = reference.Provider;
                root["activeModel"] = reference.Model;
            });
            Activate(reference.Provider, configuration);
        }
    }

    private void Activate(string provider, OpenAiChatConfiguration configuration)
    {
        ActiveConfiguration = configuration;
        catalogOwners[configuration.Model] = provider;
        automationProviders[configuration.Model] = configuration;
    }

    private void ProviderEdited(string? previous, string? name, bool connection = true)
    {
        if (previous is not null && previous != name)
        {
            providerRevisions[previous] = providerRevisions.GetValueOrDefault(previous).Next(connection);
            foreach (var model in catalogOwners.Where(pair => pair.Value == previous).Select(pair => pair.Key).ToArray())
                catalogOwners[model] = name;
        }
        if (name is not null) providerRevisions[name] = providerRevisions.GetValueOrDefault(name).Next(connection);
        RefreshProviderBindings();
    }

    public void RefreshProviderBindings()
    {
        lock (automationGate)
        {
            ActiveConfiguration = null;
            foreach (var model in catalogOwners.Keys) automationProviders.Remove(model);
            var root = ProviderRoot();
            OpenAiChatConfiguration? TryResolve(string provider, string model)
            {
                try
                {
                    if (qualifiedModels.TryGetValue(model, out var apiModel))
                        return Resolve(root, new(provider, apiModel), qualified: true);
                    return Resolve(root, new(provider, model));
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException
                    or System.ComponentModel.Win32Exception or FormatException) { return null; }
            }
            // Keep other explicitly selected models available to scheduled tasks, but
            // never allow a late tool callback to re-register a revoked configuration.
            foreach (var (model, owner) in catalogOwners.ToArray())
            {
                if (owner is not null && TryResolve(owner, model) is { } configuration)
                    automationProviders[model] = configuration;
                else catalogOwners[model] = null;
            }
            if (Text(root, "activeProvider") is { } name && Text(root, "activeModel") is { } active
                && TryResolve(name, active) is { } selected)
                Activate(name, selected);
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
            var current = GetProvider(name);
            bool credentialChanged = binding is not null
                ? !binding.Current
                : GetProviderKey(name) != key;
            if (revision != providerRevisions.GetValueOrDefault(name) || current is null ||
                current.BaseUrl != provider.BaseUrl || current.Protocol != provider.Protocol || credentialChanged)
                return new(null, "Provider changed during sync. Please sync again.");
            SetFetchedModels(name, models, outcome.Capacities);
            return outcome;
        }
    }
}
