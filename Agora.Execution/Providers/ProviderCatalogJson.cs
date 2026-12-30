using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

internal static class ProviderCatalogJson
{
    internal static List<DesktopProviderInfo> Read(JsonObject root) =>
        root["providers"] is JsonArray saved
            ? saved.OfType<JsonObject>().Select(value => ParseProvider(value, root)).OfType<DesktopProviderInfo>().ToList()
            : SeedProviders(root);

    internal static void Validate(List<DesktopProviderInfo> providers, DesktopProviderInfo provider, int index)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Name);
        if (provider.Name.Contains(':') || provider.Name.Any(char.IsControl))
            throw new ArgumentException("Provider names cannot contain colons or control characters.");
        if (providers.Where((_, i) => i != index).Any(p => string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A provider with that name already exists.");
        if (provider.BaseUrl.Length > 0)
            DesktopProviderCatalog.BuildEndpoint(provider.BaseUrl, "validation", provider.Protocol);
    }

    private static List<DesktopProviderInfo> SeedProviders(JsonObject root)
    {
        var list = new List<DesktopProviderInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, baseUrl, protocol) in DesktopProviderCatalog.ConfigurableBuiltIns)
            if (seen.Add(name)) list.Add(new(name, protocol, baseUrl, true, []));
        if (root["customProviders"] is JsonArray customs)
        {
            var baseUrls = root["providerBaseUrls"] as JsonObject;
            foreach (var custom in customs.OfType<JsonObject>())
            {
                var name = Text(custom, "name");
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;
                var baseUrl = baseUrls is not null ? Text(baseUrls, name) ?? "" : "";
                list.Add(new(name, ParseProtocol(Text(custom, "protocol")), baseUrl, false, [])
                {
                    PromptCacheEnabled = custom["anthropicCacheEnabled"]?.GetValue<bool>()
                });
            }
        }
        return list;
    }

    internal static void Write(JsonObject root, IReadOnlyList<DesktopProviderInfo> providers,
        string? previous = null, string? renamed = null)
    {
        var known = (root["providers"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(row => Text(row, "name") != null).DistinctBy(row => Text(row, "name"))
            .ToDictionary(row => Text(row, "name")!, StringComparer.Ordinal);
        var array = new JsonArray();
        foreach (var provider in providers)
        {
            var value = ToJson(provider);
            var name = renamed == provider.Name && previous != null ? previous : provider.Name;
            if (known.TryGetValue(name, out var existing))
                foreach (var (key, field) in existing)
                    if (!value.ContainsKey(key) && key != "promptCacheEnabled") value[key] = field?.DeepClone();
            array.Add(value);
        }
        root["providers"] = array;
    }

    private static JsonObject ToJson(DesktopProviderInfo provider)
    {
        var models = new JsonArray();
        foreach (var model in provider.Models) models.Add(model);
        var value = new JsonObject
        {
            ["name"] = provider.Name,
            ["protocol"] = FormatProtocol(provider.Protocol),
            ["baseUrl"] = provider.BaseUrl,
            ["builtIn"] = provider.BuiltIn,
            ["models"] = models
        };
        if (!provider.BuiltIn && provider.PromptCacheEnabled is bool enabled)
            value["promptCacheEnabled"] = enabled;
        return value;
    }

    private static DesktopProviderInfo? ParseProvider(JsonObject value, JsonObject root)
    {
        var name = Text(value, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        IReadOnlyList<string> models = value["models"] is JsonArray array
            ? [.. array.OfType<JsonValue>().Select(item => item.GetValue<string>()).Where(model => !string.IsNullOrWhiteSpace(model))]
            : [];
        if (name == OpenCodeAccount.ProviderDisplayName && value["builtIn"]?.GetValue<bool>() == true)
            return new(name, ProviderProtocol.OpenAiChat, OpenCodeAccount.GoBaseUrl, true, models);
        var builtIn = value["builtIn"]?.GetValue<bool>() ?? false;
        var cache = value["promptCacheEnabled"]?.GetValue<bool>();
        if (!builtIn && cache is null && root["customProviders"] is JsonArray customs)
            cache = customs.OfType<JsonObject>().FirstOrDefault(custom => Text(custom, "name") == name)
                ?["anthropicCacheEnabled"]?.GetValue<bool>();
        return new(name, ParseProtocol(Text(value, "protocol")), Text(value, "baseUrl") ?? "",
            builtIn, models) { PromptCacheEnabled = cache };
    }

    private static ProviderProtocol ParseProtocol(string? protocol) => (protocol ?? "").Trim().ToLowerInvariant() switch
    {
        "responses" => ProviderProtocol.OpenAiResponses,
        "anthropic" or "claude" => ProviderProtocol.Anthropic,
        "gemini" or "google" => ProviderProtocol.Gemini,
        "ollama" => ProviderProtocol.Ollama,
        _ => ProviderProtocol.OpenAiChat
    };

    private static string FormatProtocol(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.OpenAiResponses => "responses",
        ProviderProtocol.Anthropic => "anthropic",
        ProviderProtocol.Gemini => "gemini",
        ProviderProtocol.Ollama => "ollama",
        _ => "chat"
    };

    internal static string? Text(JsonObject? value, string key) =>
        value?[key] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
}
