using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public bool? ModelProviderNameOverride(DesktopModelReference model) =>
        ProviderRoot()["modelProviderNames"]?[model.Prefixed]?.GetValue<bool>();

    public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName = null, ModelContextEdit? context = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Model);
        Settings.Update(root =>
        {
            WriteModelDisplay(root, model, alias, showProviderName);
            ModelContextDefaults.Edit(root, model, model, context);
        });
    }

    private static void WriteModelDisplay(JsonObject root, DesktopModelReference model, string? alias, bool? show)
    {
        if (root["modelAliases"] is not JsonObject aliases) root["modelAliases"] = aliases = new JsonObject();
        if (string.IsNullOrWhiteSpace(alias)) aliases.Remove(model.Prefixed);
        else aliases[model.Prefixed] = alias.Trim();
        if (show is null) return;
        if (root["modelProviderNames"] is not JsonObject flags) root["modelProviderNames"] = flags = new JsonObject();
        flags[model.Prefixed] = show.Value;
    }

    // A model can move to a different provider. Persist the catalog, display
    // preferences and selection together so readers never see an intermediate ID.
    public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null)
    {
        if (original is null && model is null) throw new ArgumentNullException(nameof(model));
        if (model is not null) ArgumentException.ThrowIfNullOrWhiteSpace(model.Model);
        lock (automationGate)
        {
            Settings.Update(root =>
            {
                var providers = Providers(root);
                int Index(string name)
                {
                    int index = providers.FindIndex(p => p.Name == name);
                    return index >= 0 ? index : throw new InvalidOperationException("This provider no longer exists.");
                }
                int previous = original is null ? -1 : Index(original.Provider);
                int next = model is null ? -1 : Index(model.Provider);
                if (original is not null && !providers[previous].Models.Contains(original.Model))
                    throw new InvalidOperationException("This custom model no longer exists.");
                if (model != original)
                {
                    if (model is not null && providers[next].Models.Contains(model.Model))
                        throw new InvalidOperationException("This model already exists");
                    if (original is not null)
                    {
                        var source = providers[previous];
                        providers[previous] = source with
                        {
                            Models = previous == next
                                ? source.Models.Select(id => id == original.Model ? model!.Model : id).ToArray()
                                : source.Models.Where(id => id != original.Model).ToArray()
                        };
                        (root["modelAliases"] as JsonObject)?.Remove(original.Prefixed);
                        (root["modelProviderNames"] as JsonObject)?.Remove(original.Prefixed);
                    }
                    if (model is not null && previous != next)
                        providers[next] = providers[next] with { Models = [.. providers[next].Models, model.Model] };
                    WriteProviders(root, providers);
                    UpdateModelSelection(root, original, model);
                }
                ModelContextDefaults.Edit(root, original, model, context);
                if (model is not null) WriteModelDisplay(root, model, alias, showProviderName);
            });
            if (original == model) return;
            if (original is not null && original.Provider != model?.Provider) ProviderEdited(original.Provider, original.Provider, connection: false);
            if (model is not null) ProviderEdited(model.Provider, model.Provider, connection: false);
        }
    }

    private static readonly string[] ModelReferenceKeys = ["selectedModel", "titleGenerationModel",
        "imageTranscriptionModel", "imageGenModel", "contextCompactModel", "subagentRecommendedModel"];

    private static void UpdateModelSelection(JsonObject root, DesktopModelReference? original, DesktopModelReference? model)
    {
        static void Replace(JsonArray list, string? before, string? after, bool appendIfMissing = false)
        {
            int index = list.Count;
            if (before is not null)
            {
                var existing = list.FirstOrDefault(node => node?.GetValue<string>() == before);
                if (existing is not null)
                {
                    index = list.IndexOf(existing);
                    list.RemoveAt(index);
                }
                else if (!appendIfMissing) return;
            }
            if (after is not null && !list.Any(node => node?.GetValue<string>() == after)) list.Insert(index, after);
        }

        if (root["enabledModels"] is not JsonArray enabled) root["enabledModels"] = enabled = new JsonArray();
        Replace(enabled, original?.Prefixed, model?.Prefixed);
        if (root["customModels"] is not JsonArray custom) root["customModels"] = custom = new JsonArray();
        Replace(custom, original?.Prefixed, model?.Prefixed, appendIfMissing: true);
        if (original is not null)
        {
            foreach (var key in new[] { "imageTranscriptionEnabledModels", "subagentEnabledModels" })
                if (root[key] is JsonArray list) Replace(list, original.Prefixed, model?.Prefixed);
            foreach (var key in ModelReferenceKeys)
            {
                if (Text(root, key) != original.Prefixed) continue;
                if (model is null) root.Remove(key);
                else root[key] = model.Prefixed;
            }
        }
        bool selected = original is null
            ? string.IsNullOrWhiteSpace(Text(root, "activeModel"))
            : Text(root, "activeProvider") == original.Provider && Text(root, "activeModel") == original.Model;
        if (!selected) return;
        if (model is null && enabled.Count > 0 && DesktopModelReference.TryParse(enabled[0]?.GetValue<string>() ?? "", out var first))
            model = first;
        if (model is null) ClearSelection(root);
        else
        {
            root["activeProvider"] = model.Provider;
            root["activeModel"] = model.Model;
        }
    }
}
