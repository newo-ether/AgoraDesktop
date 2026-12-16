using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

/// <summary>
/// One entry of the desktop provider catalog: identity, wire protocol, base URL and the models the
/// user enabled for it. API keys deliberately live in <see cref="IProviderKeyVault"/> (Windows
/// Credential Manager), so this record and settings.json never carry a credential.
/// </summary>
public sealed record DesktopProviderInfo(string Name, ProviderProtocol Protocol, string BaseUrl, bool BuiltIn, IReadOnlyList<string> Models)
{
    /// <summary>Custom providers and the local runner are configured by their base URL; the key-based
    /// built-ins are configured by having a key. Mirrors the phone's providerStatus rules.</summary>
    public bool IsUrlConfigured => !BuiltIn || Protocol == ProviderProtocol.Ollama;
}

/// <summary>A selectable built-in provider the desktop can configure: display name, default base URL and wire protocol.</summary>
public sealed record DesktopProviderOption(string Name, string BaseUrl, ProviderProtocol Protocol);

public sealed partial class DesktopRuntime
{
    /// <summary>
    /// The built-in providers a desktop user can add (the configurable subset of the catalog). Exposed
    /// publicly so the settings UI can offer them in the add-provider picker without reaching into the
    /// internal catalog.
    /// </summary>
    public IReadOnlyList<DesktopProviderOption> ReadBuiltInProviderOptions() =>
        [.. DesktopProviderCatalog.ConfigurableBuiltIns.Select(option => new DesktopProviderOption(option.Name, option.BaseUrl, option.Protocol))];

    /// <summary>
    /// The catalog in display order. Once the user has ever managed providers the saved array is the
    /// source of truth; before that the catalog is the built-ins plus any custom providers a phone
    /// import carried over, computed on the fly so settings.json stays untouched until first edit.
    /// </summary>
    public IReadOnlyList<DesktopProviderInfo> ReadProviders() => Providers(ProviderRoot());

    private JsonObject ProviderRoot() => JsonNode.Parse(Settings.Read().Json)!.AsObject();

    private static List<DesktopProviderInfo> Providers(JsonObject root) =>
        root["providers"] is JsonArray saved
            ? saved.OfType<JsonObject>().Select(ParseProvider).OfType<DesktopProviderInfo>().ToList()
            : SeedProviders(root);

    public DesktopProviderInfo? GetProvider(string name) => ReadProviders().FirstOrDefault(p => p.Name == name);

    public (bool Configured, string Summary) ProviderStatus(DesktopProviderInfo provider)
    {
        try
        {
            if (provider.IsUrlConfigured)
                return provider.BaseUrl.Trim() is { Length: > 0 } url ? (true, url) : (false, "Not configured");
            return GetProviderKey(provider.Name) is { Length: > 0 } ? (true, "API key") : (false, "Not configured");
        }
        catch (System.ComponentModel.Win32Exception) { return (false, "Credential store unavailable"); }
    }

    public void SaveProvider(DesktopProviderInfo provider)
    {
        lock (automationGate)
        {
            var providers = ReadProviders().ToList();
            int index = providers.FindIndex(p => p.Name == provider.Name);
            ValidateProvider(providers, provider, index);
            if (index < 0) providers.Add(provider);
            else providers[index] = provider;
            Settings.Update(root =>
            {
                WriteProviders(root, providers);
                PruneModels(root, provider);
            });
            ProviderEdited(provider.Name, provider.Name);
        }
    }

    private static void ValidateProvider(List<DesktopProviderInfo> providers, DesktopProviderInfo provider, int index)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Name);
        if (provider.Name.Contains(':') || provider.Name.Any(char.IsControl))
            throw new ArgumentException("Provider names cannot contain colons or control characters.");
        if (providers.Where((_, i) => i != index).Any(p => string.Equals(p.Name, provider.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A provider with that name already exists.");
        if (provider.BaseUrl.Length > 0)
            DesktopProviderCatalog.BuildEndpoint(provider.BaseUrl, "validation", provider.Protocol);
    }

    public void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        lock (automationGate)
        {
            var providers = ReadProviders().ToList();
            int index = providers.FindIndex(p => p.Name == previous);
            if (previous is not null && index < 0) throw new InvalidOperationException("This provider no longer exists.");
            ValidateProvider(providers, provider, index);
            if (!string.Equals(previous, provider.Name, StringComparison.OrdinalIgnoreCase)
                && vault.Get(provider.Name) is not null)
                throw new InvalidOperationException("This name already has saved credentials. Choose a different provider name.");
            if (index < 0) providers.Add(provider);
            else providers[index] = provider with { Models = providers[index].Models };
            CommitWithVault((root, changes) =>
            {
                WriteProviders(root, providers);
                if (previous is not null && previous != provider.Name) MoveReferences(root, previous, provider.Name);
                StageKeys(root, previous, provider.Name, keys, activeId, changes);
            });
            ProviderEdited(previous, provider.Name);
        }
    }

    public void RenameProvider(string oldName, string newName)
    {
        lock (automationGate)
        {
            if (oldName == newName || GetProvider(oldName) is not { } provider) return;
            var (keys, active) = ReadProviderKeyState(oldName);
            SaveProviderDraft(oldName, provider with { Name = newName }, keys, active);
        }
    }

    public void DeleteProvider(string name)
    {
        lock (automationGate)
        {
            var providers = ReadProviders().ToList();
            if (providers.RemoveAll(p => p.Name == name) == 0) return;
            CommitWithVault((root, changes) =>
            {
                WriteProviders(root, providers);
                MoveReferences(root, name, null);
                StageKeys(root, name, null, [], null, changes);
            });
            ProviderEdited(name, null);
        }
    }

    private static void MoveReferences(JsonObject root, string oldName, string? name)
    {
        if (Text(root, "activeProvider") == oldName)
        {
            if (name is null) ClearSelection(root);
            else root["activeProvider"] = name;
        }
        if (root["enabledModels"] is JsonArray enabled)
            for (int i = enabled.Count - 1; i >= 0; i--)
            {
                var text = enabled[i]?.GetValue<string>();
                if (text is null || !text.StartsWith(oldName + ":", StringComparison.Ordinal)) continue;
                if (name is null) enabled.RemoveAt(i);
                else enabled[i] = name + text[oldName.Length..];
            }
        if (root["fetchedModels"] is JsonObject fetched && fetched.Remove(oldName, out var models) && name is not null)
            fetched[name] = models;
        if (root["modelAliases"] is JsonObject aliases)
            foreach (var entry in aliases.Where(e => e.Key.StartsWith(oldName + ":", StringComparison.Ordinal)).ToArray())
            {
                aliases.Remove(entry.Key);
                if (name is not null) aliases[name + entry.Key[oldName.Length..]] = entry.Value;
            }
    }

    /// <summary>Writes the catalog back in the given name order; any provider not mentioned keeps its
    /// position after the ordered ones.</summary>
    public void ReorderProviders(IReadOnlyList<string> order)
    {
        lock (automationGate)
        {
            var current = ReadProviders();
            var byName = current.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var reordered = new List<DesktopProviderInfo>();
            foreach (var name in order)
                if (byName.Remove(name, out var provider)) reordered.Add(provider);
            reordered.AddRange(current.Where(p => byName.ContainsKey(p.Name)));
            Settings.Update(root => WriteProviders(root, reordered));
        }
    }

    public void SetProviderModels(string name, IReadOnlyList<string> models)
    {
        lock (automationGate)
            if (GetProvider(name) is { } provider) SaveProvider(provider with { Models = models });
    }

    /// <summary>Display aliases keyed by the "Provider:model" wire format, mirroring the phone's
    /// modelAliases map. A missing or blank entry means the model shows its raw API name.</summary>
    public IReadOnlyDictionary<string, string> ReadModelAliases()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = Settings.Read().Element;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("modelAliases", out var saved)
            || saved.ValueKind != JsonValueKind.Object) return aliases;
        foreach (var property in saved.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } text)
                aliases[property.Name] = text;
        return aliases;
    }

    /// <summary>Sets or clears (blank removes) the display alias of one model reference.</summary>
    public void SetModelAlias(DesktopModelReference reference, string? alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Model);
        Settings.Update(root =>
        {
            if (root["modelAliases"] is not JsonObject aliases) root["modelAliases"] = aliases = new JsonObject();
            if (string.IsNullOrWhiteSpace(alias)) aliases.Remove(reference.Prefixed);
            else aliases[reference.Prefixed] = alias.Trim();
        });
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
                list.Add(new(name, ParseProtocol(Text(custom, "protocol")), baseUrl, false, []));
            }
        }
        return list;
    }

    private static void WriteProviders(JsonObject root, IReadOnlyList<DesktopProviderInfo> providers)
    {
        var array = new JsonArray();
        foreach (var provider in providers) array.Add(ToJson(provider));
        root["providers"] = array;
    }

    private static JsonObject ToJson(DesktopProviderInfo provider)
    {
        var models = new JsonArray();
        foreach (var model in provider.Models) models.Add(model);
        return new JsonObject
        {
            ["name"] = provider.Name,
            ["protocol"] = FormatProtocol(provider.Protocol),
            ["baseUrl"] = provider.BaseUrl,
            ["builtIn"] = provider.BuiltIn,
            ["models"] = models
        };
    }

    private static DesktopProviderInfo? ParseProvider(JsonObject value)
    {
        var name = Text(value, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        IReadOnlyList<string> models = value["models"] is JsonArray array
            ? [.. array.OfType<JsonValue>().Select(item => item.GetValue<string>()).Where(model => !string.IsNullOrWhiteSpace(model))]
            : [];
        return new(name, ParseProtocol(Text(value, "protocol")), Text(value, "baseUrl") ?? "",
            value["builtIn"]?.GetValue<bool>() ?? false, models);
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

    private static string? Text(JsonObject? value, string key) =>
        value?[key] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
}