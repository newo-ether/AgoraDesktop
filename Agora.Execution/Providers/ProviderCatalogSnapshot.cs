using System.Text.Json.Nodes;

namespace Agora.Execution;

// One synchronous catalog read. Never retain this cache past
// the operation: a different login or key must be observed on the next read.
internal sealed class ProviderCatalogSnapshot(JsonObject root, IReadOnlyList<DesktopProviderInfo> providers,
    Func<string, string?> readKey, Func<string, DesktopRuntime.AccountBinding?> bindAccount,
    string? changingConnection = null)
{
    private readonly Dictionary<string, DesktopProviderInfo> byName =
        providers.DistinctBy(p => p.Name).ToDictionary(p => p.Name, StringComparer.Ordinal);
    private readonly HashSet<string> enabled = (root["enabledModels"] as JsonArray)?.OfType<JsonValue>()
        .Select(item => item.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
    private readonly Dictionary<string, HashSet<string>> modelsByProvider = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DesktopRuntime.AccountBinding?> accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> unavailable = new(StringComparer.Ordinal);

    internal static bool Unavailable(Exception error) => error is System.ComponentModel.Win32Exception
        or System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException;

    internal string? ReadKey(string name) =>
        keys.TryGetValue(name, out var key) ? key : keys[name] = readKey(name);

    private bool TryKey(string name, out string? key)
    {
        key = null;
        if (unavailable.Contains(name)) return false;
        try { key = ReadKey(name); }
        catch (Exception failure) when (Unavailable(failure))
        {
            unavailable.Add(name);
            return false;
        }
        return true;
    }

    private DesktopRuntime.AccountBinding? Account(string name)
    {
        if (!accounts.TryGetValue(name, out var account)) accounts[name] = account = bindAccount(name);
        return account;
    }

    internal bool AccountsCurrent => accounts.All(pair => pair.Value?.Current ?? (bindAccount(pair.Key) == null));

    private bool Configured(DesktopProviderInfo provider)
    {
        if (provider.IsAccountProvider) return Account(provider.Name) is not null;
        return !string.IsNullOrWhiteSpace(provider.BaseUrl) &&
            (provider.IsUrlConfigured || TryKey(provider.Name, out var key) && !string.IsNullOrEmpty(key));
    }

    private HashSet<string> Models(DesktopProviderInfo provider)
    {
        if (!modelsByProvider.TryGetValue(provider.Name, out var models))
            modelsByProvider[provider.Name] = models = ModelIds(root, provider);
        return models;
    }

    internal static HashSet<string> ModelIds(JsonObject root, DesktopProviderInfo provider)
    {
        var ids = provider.Models.ToHashSet(StringComparer.Ordinal);
        if ((root["fetchedModels"] as JsonObject)?[provider.Name] is JsonArray fetched)
            foreach (var model in fetched.OfType<JsonValue>()) ids.Add(model.GetValue<string>());
        return ids;
    }

    internal OpenAiChatConfiguration? Resolve(DesktopModelReference reference, bool qualified = false)
    {
        var provider = byName.GetValueOrDefault(reference.Provider);
        if (provider is null || !enabled.Contains(reference.Prefixed) || !Models(provider).Contains(reference.Model)) return null;
        if (provider.IsAccountProvider)
        {
            var binding = Account(provider.Name);
            if (binding is null) return null;
            // AccountsCurrent checks the live login and old connection. Only
            // the proposed transport belongs to the revision about to commit.
            if (provider.Name == changingConnection) binding = binding.ForNextConnection();
            bool isChatGpt = string.Equals(provider.Name, ChatGptAccount.ProviderDisplayName, StringComparison.Ordinal);
            var (baseUrl, protocol) = DesktopProviderCatalog.AccountTarget(provider);
            var accountEndpoint = DesktopProviderCatalog.BuildEndpoint(baseUrl, reference.Model, protocol);
            return new(accountEndpoint, qualified ? reference.Prefixed : reference.Model, bearerToken: null, protocol: protocol, apiModel: reference.Model)
            {
                CatalogProvider = reference.Provider,
                AccountTransport = new AccountTransportOptions(
                    accountEndpoint,
                    binding.ResolveHeadersAsync,
                    binding.ReauthorizeAsync,
                    IsChatGptAccount: isChatGpt,
                    RetryRateLimit: !isChatGpt,
                    IsOpenCodeAccount: provider.Name == OpenCodeAccount.ProviderDisplayName,
                    Current: () => binding.Current)
            };
        }
        if (!TryKey(provider.Name, out var key)) return null;
        if (!provider.IsUrlConfigured && string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(provider.BaseUrl)) return null;
        var endpoint = DesktopProviderCatalog.BuildEndpoint(provider.BaseUrl, reference.Model, provider.Protocol);
        return new(endpoint, qualified ? reference.Prefixed : reference.Model, key, protocol: provider.Protocol, apiModel: reference.Model)
        {
            CatalogProvider = reference.Provider,
            PromptCache = DesktopProviderCatalog.PromptCacheFor(provider.Name, provider.BuiltIn, provider.PromptCacheEnabled)
        };
    }

    internal ChatModelState Chats(string? modelId, bool webSelector)
    {
        var choices = new List<ChatModelChoice>();
        var names = new DesktopModelNames(root, providers);
        foreach (var provider in providers)
        {
            var ids = Models(provider);
            var models = ids.Where(id => enabled.Contains(provider.Name + ":" + id))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (models.Length == 0 || !Configured(provider)) continue;
            foreach (var model in models)
            {
                var reference = new DesktopModelReference(provider.Name, model);
                choices.Add(new(reference, names.Label(reference)));
            }
        }
        // WebUiChatSession sorts by provider and API name, independently of aliases.
        if (webSelector)
            choices = choices.OrderBy(choice => names.ProviderName(choice.Reference.Provider), StringComparer.OrdinalIgnoreCase)
                .ThenBy(choice => names.ApiName(choice.Reference.Model), StringComparer.OrdinalIgnoreCase).ToList();
        if (string.IsNullOrEmpty(modelId))
            modelId = root["activeProvider"]?.GetValue<string>() + ":" + root["activeModel"]?.GetValue<string>();
        var selected = choices.FirstOrDefault(c => c.Reference.Prefixed == modelId);
        // Early desktop conversations stored raw IDs. Never guess between two endpoints.
        if (selected is null && choices.Where(c => c.Reference.Model == modelId).Take(2).ToArray() is [var unique])
            selected = unique;
        if (selected is null) return new(choices, null, null);
        var configuration = Resolve(selected.Reference, qualified: true);
        if (configuration is null) return new(choices, null, null);
        return new(choices, selected, configuration);
    }
}
