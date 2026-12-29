using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// A retained model page owns display data only. All lists and labels refer to
// one document, with no parent links back to other settings or credentials.
internal class ModelCatalogView
{
    private readonly JsonObject? contexts;
    public int DefaultContextWindow { get; }
    public IReadOnlyList<DesktopProviderInfo> Providers { get; }
    public IReadOnlyList<DesktopModelReference> Enabled { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Fetched { get; }
    public DesktopModelNames Names { get; }
    public DesktopModelReference? Active { get; }

    internal ModelCatalogView(JsonObject root, IReadOnlyList<DesktopProviderInfo> providers)
    {
        Providers = providers;
        Enabled = ReadEnabled(root);
        Fetched = ReadFetched(root);
        Names = new(root, providers, detach: true);
        Active = ReadActive(root);
        DefaultContextWindow = GenerationParameters.NormalizeContext(root["contextTokenBudget"]?.GetValue<int>() ?? 262144);
        contexts = root["modelContextWindows"]?.DeepClone() as JsonObject;
    }

    public bool? ModelProviderNameOverride(DesktopModelReference model) => Names.ProviderNameOverride(model);

    public int? ModelContextOverride(DesktopModelReference model) =>
        contexts?[model.Prefixed] is JsonValue value && value.TryGetValue<int>(out var size) && ModelContextDefaults.Valid(size)
            ? size : null;

    protected static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("Failed to submit. Please try again.");
    }

    protected void ValidateDisplay(JsonObject root, DesktopModelReference? original,
        DesktopModelReference? target, ref string? alias, ref bool? show, ModelContextEdit? context)
    {
        foreach (var id in new[] { original, target }.OfType<DesktopModelReference>().Distinct())
        {
            var currentAlias = root["modelAliases"]?[id.Prefixed]?.GetValue<string>() ?? "";
            var flag = root["modelProviderNames"]?[id.Prefixed]?.GetValue<bool>();
            if (Names.RawAlias(id) != currentAlias)
            {
                Require(original == target && alias == Names.RawAlias(id));
                alias = currentAlias;
            }
            if (ModelProviderNameOverride(id) != flag)
            {
                bool initial = ModelProviderNameOverride(id) ?? !Providers.First(p => p.Name == id.Provider).BuiltIn;
                Require(original == target && show == initial);
                show = flag;
            }
            if (context != null || original != target)
                Require(JsonNode.DeepEquals(contexts?[id.Prefixed], root["modelContextWindows"]?[id.Prefixed]));
        }
    }

    protected static DesktopModelReference? ReadActive(JsonObject root) =>
        root["activeProvider"]?.GetValue<string>() is { Length: > 0 } name && root["activeModel"]?.GetValue<string>() is { Length: > 0 } model
            ? new(name, model) : null;

    internal static IReadOnlyList<DesktopModelReference> ReadEnabled(JsonObject root)
    {
        if (root["enabledModels"] is not JsonArray array) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var references = new List<DesktopModelReference>();
        foreach (var item in array.OfType<JsonValue>())
            if (item.TryGetValue<string>(out var text) && DesktopModelReference.TryParse(text, out var reference)
                && seen.Add(reference.Prefixed)) references.Add(reference);
        return references;
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetched(JsonObject root)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (root["fetchedModels"] is not JsonObject map) return result;
        foreach (var item in map)
        {
            if (item.Value is not JsonArray array) continue;
            var models = array.OfType<JsonValue>().Select(field => field.GetValue<string>())
                .Where(model => !string.IsNullOrWhiteSpace(model)).ToList();
            if (models.Count > 0) result[item.Key] = models;
        }
        return result;
    }
}
