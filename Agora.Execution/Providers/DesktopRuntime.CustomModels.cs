using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public bool? ModelProviderNameOverride(DesktopModelReference model) =>
        ProviderRoot()["modelProviderNames"]?[model.Prefixed]?.GetValue<bool>();

    public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName = null, ModelContextEdit? context = null) =>
        EditModel(null, model, model, alias, showProviderName, context, custom: false);

    public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null) =>
        EditModel(null, original, model, alias, showProviderName, context, custom: true);

    private void EditModel(ModelSelection? view, DesktopModelReference? original, DesktopModelReference? model,
        string? alias, bool? showProviderName, ModelContextEdit? context, bool custom)
    {
        if (original is null && model is null) throw new ArgumentNullException(nameof(model));
        if (!custom) ArgumentException.ThrowIfNullOrWhiteSpace(model!.Provider);
        if (model is not null) ArgumentException.ThrowIfNullOrWhiteSpace(model.Model);
        void Apply(JsonObject root)
        {
            var providers = custom || view != null ? Providers(root) : [];
            var display = alias;
            var show = showProviderName;
            view?.ValidateEdit(root, providers, original, model, ref display, ref show, context, custom);
            ModelCatalogEdit.Apply(root, providers, original, model, display, show, context, custom);
            if (original != model) ProviderCatalogJson.Write(root, providers);
        }

        if (original == model)
        {
            lock (automationGate) Settings.Update(Apply);
            return;
        }

        var affected = new[] { original?.Provider, model?.Provider }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var verify = CaptureCatalogOwners(affected);
        providerKeys.ReadPublished(Settings, root =>
        {
            lock (automationGate)
            {
                verify();
                Apply(root);
            }
            return (root, refresh: PrepareBindings(root));
        }, (expected, edit) =>
        {
            verify();
            return PublishCatalog(expected, edit.root, edit.refresh, affected);
        });
    }
}
