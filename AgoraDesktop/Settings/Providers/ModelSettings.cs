using System;
using System.Collections.Generic;
using System.Linq;
using static AgoraDesktop.ProviderUi;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class ModelSettings
{
    private readonly IModelSettings catalog;
    private readonly ProviderModelSync syncOwner;
    private readonly IProviderSettingsHost host;
    private readonly ModelEditor _editor;
    private DesktopSettingsPage? _page;

    public ModelSettings(IModelSettings catalog, ProviderModelSync syncOwner, IProviderSettingsHost host)
    {
        this.catalog = catalog;
        this.syncOwner = syncOwner;
        this.host = host;
        _editor = new(catalog, host, RenderModelsSettings);
    }

    public void Open(DesktopSettingsPage page)
    {
        _page = page;
        RenderModelsSettings();
    }

    public void Detach()
    {
        _page = null;
        _modelSearchInput = null;
    }

    public void ModelsSynced()
    {
        RenderModelsSettings();
        host.ModelsChanged();
    }

    private bool _syncingModels;
    private string _modelSearchQuery = "";
    private TextBox? _modelSearchInput;
    // Expansion state of the provider group headers, keyed "manual:<provider>" / "auto:<provider>".
    private readonly Dictionary<string, bool> _modelGroupExpanded = new(StringComparer.Ordinal);

    private Control DefaultModelsGroup()
    {
        var enabled = catalog.ReadEnabledModels();
        var names = catalog.ReadModelNames();
        var (activeProvider, activeModel) = catalog.ReadActiveSelection();

        var defaultRows = new List<Control>();
        if (enabled.Count == 0)
            defaultRows.Add(DesktopSettingsPage.Empty("SettingsModelsEmpty", UiText.Get("No models enabled"), "", RoundedIcons.Layers, minHeight: 66));
        else
        {
            var chosen = enabled.FirstOrDefault(reference => string.Equals(reference.Provider, activeProvider, StringComparison.Ordinal)
                && string.Equals(reference.Model, activeModel, StringComparison.Ordinal));
            defaultRows.Add(DesktopSettingsPage.Row("SettingsModelDefault",
                chosen is null ? UiText.Get("Select Default Model") : names.Alias(chosen),
                chosen?.Provider ?? "", chosen is null ? RoundedIcons.Layers : ProviderIcons.For(chosen.Provider),
                () => _ = OpenDefaultModelPickerAsync()));
        }
        return DesktopSettingsPage.Group("Default Model", defaultRows.ToArray());
    }

    private void RenderModelsSettings()
    {
        if (_page == null || !host.IsCurrent(_page)) return;
        var body = _page.Body;
        var previous = body.GetVisualDescendants().OfType<MaterialSyncButton>().FirstOrDefault()?.Progress;
        body.Children.Clear();
        var providers = catalog.ReadProviders();
        var enabled = catalog.ReadEnabledModels();
        var enabledKeys = enabled.Select(reference => reference.Prefixed).ToHashSet(StringComparer.Ordinal);
        var fetched = catalog.ReadFetchedModels();
        var names = catalog.ReadModelNames();
        body.Children.Add(DefaultModelsGroup());

        var customRows = new List<Control>();
        var customGroups = providers.Where(provider => provider.Models.Count > 0).ToList();
        foreach (var provider in customGroups)
        {
            string key = "manual:" + provider.Name;
            AddModelGroup(customRows, key, provider, provider.Models.Order(StringComparer.OrdinalIgnoreCase).ToArray(), enabledKeys, false, names, "Custom");
        }
        if (customGroups.Count == 0)
            customRows.Insert(0, DesktopSettingsPage.Empty("SettingsModelsManualEmpty", UiText.Get("No custom models added"), "", RoundedIcons.Layers));
        customRows.Add(DesktopSettingsPage.Add("SettingsAddCustomModel", UiText.Get("Add Custom Model"), () => _ = _editor.OpenCustomModelDialogAsync()));
        body.Children.Add(DesktopSettingsPage.Group("Custom Models", customRows.ToArray()));

        var sync = new MaterialSyncButton("SettingsModelsSync", UiText.Get("Sync from All Providers"), UiText.Get("Syncing..."),
            UiText.Get("Fetch the latest model list for all configured APIs"), "ModelSyncSpinner", _syncingModels, host.ReducedMotion, previous);
        sync.Click += (_, _) => { if (sync.IsLoaded) _ = SyncAllModelsAsync(sync); };
        var fetchedRows = new List<Control> { sync, BuildModelSearchField() };
        string query = _modelSearchQuery.Trim();
        bool searchActive = query.Length > 0;
        bool any = false;
        foreach (var provider in providers.Where(provider => fetched.TryGetValue(provider.Name, out _)))
        {
            var models = fetched[provider.Name].Except(provider.Models, StringComparer.Ordinal)
                .Where(model => !searchActive || names.Matches(new(provider.Name, model), query)).ToList();
            if (models.Count == 0) continue;
            any = true;
            string key = "auto:" + provider.Name;
            // A provider that first appears while a search is active joins expanded, like the phone.
            if (!_modelGroupExpanded.ContainsKey(key)) _modelGroupExpanded[key] = searchActive;
            AddModelGroup(fetchedRows, key, provider, models, enabledKeys, searchActive, names, "Fetched");
        }
        if (!any)
            fetchedRows.Add(DesktopSettingsPage.Empty("SettingsModelsFetchedEmpty",
                searchActive ? UiText.Get("No matching models") : UiText.Get("No fetched models"), "", RoundedIcons.Search));
        body.Children.Add(DesktopSettingsPage.Group("Fetched Models", fetchedRows.ToArray()));
    }

    private async Task SyncAllModelsAsync(MaterialSyncButton button)
    {
        if (_syncingModels || host.DialogOpen) return;
        var targets = catalog.ReadProviders().Where(p => catalog.ProviderStatus(p).Configured).Select(p => p.Name).ToList();
        if (targets.Count == 0) { host.Notice(UiText.Get("Configure a provider before syncing.")); return; }
        _syncingModels = true;
        button.SetSyncing(true);
        var synced = 0;
        var failures = new List<string>();
        try
        {
            foreach (var name in targets)
            {
                if (syncOwner.Stopped) return;
                try
                {
                    var outcome = await syncOwner.FetchAsync(name);
                    if (outcome.Models is not null) synced++;
                    else failures.Add(name + ": " + outcome.Error);
                }
                catch (Exception error) { failures.Add(name + ": " + error.GetType().Name); }
                if (!syncOwner.Stopped) host.ModelsChanged();
            }
        }
        finally { _syncingModels = false; }
        if (syncOwner.Stopped) return;
        RenderModelsSettings();
        host.Notice(failures.Count == 0
                ? UiText.Format("Successfully synced %1$d provider(s)", synced)
                : UiText.Format("Synced: %1$s; Failed: %2$s", synced, string.Join("; ", failures)));
    }

    private Control BuildModelSearchField()
    {
        var border = new MaterialSearchField("SettingsModelSearch", _modelSearchQuery, UiText.Get("Search models…"), fullSize: true);
        var input = border.Input;
        _modelSearchInput = input;
        input.TextChanged += (_, _) =>
        {
            if (input != _modelSearchInput || _page == null || !host.IsCurrent(_page)) return;
            string text = input.Text ?? "";
            if (string.Equals(text, _modelSearchQuery, StringComparison.Ordinal)) return;
            bool wasActive = _modelSearchQuery.Trim().Length > 0;
            _modelSearchQuery = text;
            bool isActive = text.Trim().Length > 0;
            // Like the phone: switching the search on expands every fetched group, switching it off
            // collapses them again; custom groups keep their own state throughout.
            if (wasActive != isActive)
                foreach (var key in _modelGroupExpanded.Keys.Where(key => key.StartsWith("auto:", StringComparison.Ordinal)).ToList())
                    _modelGroupExpanded[key] = isActive;
            RenderModelsSettings();
            FocusEnd(_modelSearchInput);
        };
        return border;
    }

    /// <summary>The collapsible provider header above a group's model rows: name, the enabled/total
    /// count, the leading provider icon and a chevron, mirroring the phone's SettingsModelProviderGroups.</summary>
    private void AddModelGroup(List<Control> rows, string key, DesktopProviderInfo provider, IReadOnlyList<string> models,
        HashSet<string> enabledKeys, bool searchActive, DesktopModelNames names, string prefix)
    {
        bool expanded = _modelGroupExpanded.GetValueOrDefault(key);
        string Status() => UiText.Format(searchActive ? "%1$d enabled · %2$d matches" : "%1$d enabled · %2$d total",
            models.Count(model => enabledKeys.Contains(provider.Name + ":" + model)), models.Count);
        var arrow = new WebIcon { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        arrow.Bind(WebIcon.ForegroundProperty, arrow.GetResourceObservable("Muted"));
        DesktopModelGroup group = null!;
        var header = DesktopSettingsPage.Row("SettingsModelGroup" + SafeName(key), provider.Name, Status(),
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () =>
            {
                _modelGroupExpanded[key] = expanded = !expanded;
                Update(true);
            }, arrow);
        group = new DesktopModelGroup(header, () =>
        {
            var block = new StackPanel();
            foreach (var model in models)
                block.Children.Add(BuildModelRow(provider, model, enabledKeys, names, prefix, () =>
                {
                    var label = header.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Name == header.Name + "Description");
                    if (label != null) label.Text = Status();
                }));
            return block;
        }, host.ReducedMotion);
        rows.Add(group);
        Update(false);

        void Update(bool animate)
        {
            arrow.Data = StreamGeometry.Parse(expanded ? RoundedIcons.KeyboardArrowUp : RoundedIcons.KeyboardArrowDown);
            group.SetExpanded("ModelBlock" + SafeName(key), expanded, animate);
        }
    }

    private Control BuildModelRow(DesktopProviderInfo provider, string model, HashSet<string> enabledKeys,
        DesktopModelNames names, string namePrefix, Action changed)
    {
        var reference = new DesktopModelReference(provider.Name, model);
        bool on = enabledKeys.Contains(reference.Prefixed);
        // Trailing controls like the phone: an Edit icon button (primary tint) plus a Checkbox.
        // Custom models edit their ID and alias; fetched models only rename (alias).
        var editGlyph = new WebIcon { Data = StreamGeometry.Parse(RoundedIcons.Edit), Width = 20, Height = 20 };
        editGlyph.Bind(WebIcon.ForegroundProperty, editGlyph.GetResourceObservable("Primary"));
        var edit = MaterialControls.IconButton(namePrefix + "Edit" + SafeName(reference.Prefixed), UiText.Format(namePrefix == "Custom" ? "Edit %1$s" : "Rename %1$s", model), editGlyph, 40);
        edit.Margin = new Thickness(4, 0);
        edit.Click += (_, e) => { e.Handled = true;
            if (!edit.IsLoaded) return;
            if (namePrefix == "Custom") _ = _editor.OpenCustomModelDialogAsync(reference);
            else _ = _editor.OpenRenameModelDialogAsync(provider, model); };
        var check = new MaterialCheckBox(compact: false, reduced: host.ReducedMotion) { Classes = { "modelCheck" }, Width = 48, Height = 48, IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(check, UiText.Format(on ? "Disable %1$s" : "Enable %1$s", provider.Name + " " + model));
        check.IsCheckedChanged += (_, _) =>
        {
            if (!check.IsLoaded || _page == null || !host.IsCurrent(_page)) return;
            bool selected = check.IsChecked == true;
            ToggleEnabledModel(provider, model, selected);
            if (selected) enabledKeys.Add(reference.Prefixed); else enabledKeys.Remove(reference.Prefixed);
            Avalonia.Automation.AutomationProperties.SetName(check, UiText.Format(selected ? "Disable %1$s" : "Enable %1$s", provider.Name + " " + model));
            changed();
        };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(edit); trailing.Children.Add(check);
        var row = DesktopSettingsPage.Row(namePrefix + "Model" + SafeName(provider.Name + model),
            names.Alias(reference), names.ApiName(model), null, () => { }, trailing);
        row.CornerRadius = default;
        return row;
    }

    private void ToggleEnabledModel(DesktopProviderInfo provider, string model, bool enable)
    {
        var enabled = catalog.ReadEnabledModels().ToList();
        var reference = new DesktopModelReference(provider.Name, model);
        if (enable) { if (!enabled.Contains(reference)) enabled.Add(reference); }
        else enabled.RemoveAll(existing => existing.Prefixed == reference.Prefixed);
        var (activeProvider, activeModel) = catalog.ReadActiveSelection();
        catalog.SetEnabledModels(enabled);
        host.ModelsChanged();
        if (enable && activeProvider.Length == 0)
            ApplyProviderModel(provider, model);
        else if (!enable && string.Equals(activeProvider, provider.Name, StringComparison.Ordinal)
            && string.Equals(activeModel, model, StringComparison.Ordinal))
        {
            if (enabled.Count > 0 && catalog.GetProvider(enabled[0].Provider) is { } next)
                ApplyProviderModel(next, enabled[0].Model);
        }
        // Keep the input target, focus, ripple and check animation mounted.
        if (_page is { } page && host.IsCurrent(page) && page.Body.Children.Count > 0)
            page.Body.Children[0] = DefaultModelsGroup();
    }

    private async Task OpenDefaultModelPickerAsync()
    {
        if (host.DialogOpen) return;
        var enabled = catalog.ReadEnabledModels();
        if (enabled.Count == 0) return;
        var (activeProvider, activeModel) = catalog.ReadActiveSelection();
        var names = catalog.ReadModelNames();
        var dialog = new WebPageDialog(UiText.Get("Select Default Model"), host.ReducedMotion);
        var options = new StackPanel { Name = "DefaultModelOptions", HorizontalAlignment = HorizontalAlignment.Stretch };
        DesktopModelReference? picked = null;
        foreach (var reference in enabled)
        {
            bool selected = string.Equals(reference.Provider, activeProvider, StringComparison.Ordinal)
                && string.Equals(reference.Model, activeModel, StringComparison.Ordinal);
            var labels = MaterialModelChoice.Labels(names, reference.Prefixed, selected, "");
            var radio = new MaterialRadioButton { Name = "DefaultModelChoice" + SafeName(reference.Prefixed), GroupName = "default-model",
                HorizontalAlignment = HorizontalAlignment.Stretch, IsChecked = selected,
                Content = labels, Padding = new Thickness(0, 8) };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) { picked = reference; dialog.Dismiss("picked"); } };
            options.Children.Add(radio);
        }
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, host.ClientHeight - 240),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var close = MaterialControls.DialogAction("Close", "CloseDefaultModel"); close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        if (await host.ShowAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)) == "picked"
            && picked is { } choice && catalog.GetProvider(choice.Provider) is { } provider)
        {
            ApplyProviderModel(provider, choice.Model);
            RenderModelsSettings();
        }
    }

    private void ApplyProviderModel(DesktopProviderInfo provider, string model)
    {
        try
        {
            var reference = new DesktopModelReference(provider.Name, model);
            catalog.SelectProviderModel(reference);
            host.ModelsChanged();
            host.Notice(UiText.Format("Using %1$s", catalog.ReadModelNames().Label(reference)));
        }
        catch (Exception error) { host.Notice(UiText.Detail(UiText.Get("Could not use this model"), error.Message)); }
    }
}
