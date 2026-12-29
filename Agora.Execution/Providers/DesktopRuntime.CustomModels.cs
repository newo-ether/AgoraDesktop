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
        lock (automationGate)
        {
            Settings.Update(root =>
            {
                var providers = custom || view != null ? Providers(root) : [];
                view?.ValidateEdit(root, providers, original, model, ref alias, ref showProviderName, context, custom);
                ModelCatalogEdit.Apply(root, providers, original, model, alias, showProviderName, context, custom);
                if (original != model) WriteProviders(root, providers);
            });
            if (original == model) return;
            if (original is not null && original.Provider != model?.Provider)
                ProviderEdited(original.Provider, original.Provider, connection: false);
            if (model is not null) ProviderEdited(model.Provider, model.Provider, connection: false);
        }
    }
}
