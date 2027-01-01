using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Execution;

// Display-only rules shared with Android's CustomProviderIdentity.kt.
// Never write generated labels into the catalog, request model or alias map.
public sealed class DesktopModelNames
{
    private readonly string language;
    private readonly JsonObject? aliases;
    private readonly JsonObject? visibility;
    private readonly Dictionary<string, string> providerNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> providersByName = new(StringComparer.Ordinal);
    private const RegexOptions Pattern = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex ProviderId = new(
        @"custom-provider-[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}", Pattern);

    internal DesktopModelNames(JsonObject root, IEnumerable<DesktopProviderInfo> providers, bool detach = false)
    {
        language = ToolStrings.Language(root["appLanguage"] is JsonValue setting &&
            setting.TryGetValue<string>(out var code) ? code : null);
        aliases = root["modelAliases"] as JsonObject;
        visibility = root["modelProviderNames"] as JsonObject;
        // A retained settings page needs only these two leaf maps. Do not let
        // a JsonNode.Parent link keep the entire settings document alive.
        if (detach)
        {
            aliases = aliases?.DeepClone().AsObject();
            visibility = visibility?.DeepClone().AsObject();
        }
        foreach (var provider in providers)
            providersByName[provider.Name] = provider.BuiltIn;
        if (root["customProviders"] is not JsonArray customs) return;
        foreach (var provider in customs.OfType<JsonObject>())
        {
            if (provider["name"]?.GetValue<string>() is not { Length: > 0 } name) continue;
            if (provider["id"]?.GetValue<string>() is { Length: > 0 } id) providerNames.TryAdd(id, name);
            if (provider["legacyNames"] is JsonArray legacy)
                foreach (var value in legacy.OfType<JsonValue>()) providerNames.TryAdd(value.GetValue<string>(), name);
        }
    }

    // Only the built-in identity selects a template. Never re-translate a custom name or alias.
    public static string AccountLabel(string name, string language) =>
        DesktopProviderCatalog.IsAccountProvider(name)
            ? ToolStrings.Get(language, "provider_account_name", name[..^" Account".Length])
            : name;

    public string ProviderName(string key) =>
        DesktopProviderCatalog.IsAccountProvider(key) && providersByName.GetValueOrDefault(key, !providerNames.ContainsKey(key))
            ? AccountLabel(key, language)
            : ProviderId.Replace(providerNames.GetValueOrDefault(key, key), "Custom");

    // Android replaceCustomProviderIdsForDisplay: visible text, never stored names.
    public string DisplayText(string text) => ReplaceIds(text);

    private string ReplaceIds(string text) => text.Contains("custom-provider-", StringComparison.OrdinalIgnoreCase)
        ? ProviderId.Replace(text, match => ProviderName(match.Value)) : text;

    public string ApiName(string model) => ReplaceIds(model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model);

    public string RawAlias(DesktopModelReference model) => aliases?[model.Prefixed]?.GetValue<string>() ?? "";

    public string Alias(DesktopModelReference model)
    {
        var alias = RawAlias(model);
        return string.IsNullOrWhiteSpace(alias) ? Infer(ApiName(model.Model)) : ReplaceIds(alias);
    }

    internal bool? ProviderNameOverride(DesktopModelReference model) => visibility?[model.Prefixed]?.GetValue<bool>();

    public string Label(DesktopModelReference model)
    {
        bool show = ProviderNameOverride(model) ?? !providersByName.GetValueOrDefault(model.Provider);
        var alias = Alias(model);
        return show ? $"{alias} ({ProviderName(model.Provider)})" : alias;
    }

    public string Label(string id) => DesktopModelReference.TryParse(id, out var model)
        && (providersByName.ContainsKey(model.Provider) || providerNames.ContainsKey(model.Provider) ||
            DesktopProviderCatalog.IsAccountProvider(model.Provider) || ProviderId.IsMatch(model.Provider))
        ? Label(model) : Infer(ApiName(id));

    public bool Matches(DesktopModelReference model, string query)
    {
        bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        return Contains(model.Prefixed) || Contains(ProviderName(model.Provider)) ||
            Contains(ReplaceIds(RawAlias(model))) || Contains(Infer(ApiName(model.Model)));
    }

    private static readonly string[] Brands =
        ["AI", "API", "Claude", "Cohere", "Command", "DeepSeek", "Gemini", "Gemma", "GPT", "Grok", "Kimi", "Llama",
         "LLM", "MiniCPM", "Mistral", "Mixtral", "Nova", "Phi", "Qwen", "QwQ", "VL", "VLM"];

    private static readonly Regex Variant = new(@":(?:batch|free)$", Pattern);
    private static readonly Regex Gemini = new(@"^(gemini-[a-z0-9](?:[a-z0-9._-]*[a-z0-9])?)-preview$", Pattern);
    private static readonly Regex Nova = new(@"^nova-([0-9]+(?:\.[0-9]+)?)-(.+)-v[0-9]+(?::[0-9]+)?$", Pattern);
    private const string Family = @"(?<family>[a-z][a-z0-9]*(?:-[a-z][a-z0-9]*)*)";
    private const string Version = @"(?<version>[0-9]{1,2}(?:-[0-9]{1,2})?)";
    private const string Suffix = @"(?:-(?<snapshot>[0-9]{8}))?(?:-fast)?$";
    private static readonly Regex FamilyFirst = new("^claude-" + Family + "-" + Version + Suffix, Pattern);
    private static readonly Regex VersionFirst = new("^claude-" + Version + "-" + Family + Suffix, Pattern);

    internal static string Infer(string id)
    {
        id = id.Trim();
        if (id.Length == 0) return id;
        var tail = id[(id.LastIndexOf('/') + 1)..].Trim();
        if (tail.Length == 0) tail = id;
        var slug = Variant.Replace(tail, "");
        if (slug.Length == 0) slug = tail;
        if (Gemini.Match(slug) is { Success: true } gemini) return Humanize(gemini.Groups[1].Value);
        if (slug.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            var match = FamilyFirst.Match(slug);
            bool versionFirst = !match.Success;
            if (versionFirst) match = VersionFirst.Match(slug);
            if (match.Success && (!match.Groups["snapshot"].Success ||
                DateOnly.TryParseExact(match.Groups["snapshot"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            {
                string family = Humanize(match.Groups["family"].Value);
                string version = match.Groups["version"].Value.Replace('-', '.');
                return versionFirst ? $"Claude {version} {family}" : $"Claude {family} {version}";
            }
        }
        if (Nova.Match(slug) is { Success: true } nova)
            return $"Nova {nova.Groups[1].Value} {Humanize(nova.Groups[2].Value)}";
        var name = Humanize(slug);
        return name.Length == 0 ? id : name;
    }

    private static string Humanize(string slug) =>
        string.Join(" ", Regex.Split(slug, @"[-_\s]+").Where(s => s.Length != 0).Select(Token));

    private static string Token(string value)
    {
        string part = value.ToLowerInvariant();
        foreach (string brand in Brands)
        {
            if (!part.StartsWith(brand, StringComparison.OrdinalIgnoreCase)) continue;
            if (part.Length == brand.Length) return brand;
            if (char.IsDigit(part[brand.Length])) return brand + (brand == "Qwen" ? " " : "") + part[brand.Length..];
        }
        return part switch
        {
            "mimo" => "MiMo",
            "minimax" => "MiniMax",
            "glm" or "oss" or "tts" or "a3b" or "a70b" or "e4b" => part.ToUpperInvariant(),
            _ when Regex.IsMatch(part, @"^(?:a\d+\.\d+b|\d+(?:\.\d+)?[bkmt])$") => part.ToUpperInvariant(),
            _ => char.ToUpperInvariant(part[0]) + part[1..]
        };
    }
}
