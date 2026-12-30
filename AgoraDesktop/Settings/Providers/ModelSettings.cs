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
    private readonly ModelEdits edits;
    private DesktopSettingsPage? _page;
    private long rendering;

    public ModelSettings(IModelSettings catalog, ProviderModelSync syncOwner, IProviderSettingsHost host)
    {
        this.catalog = catalog;
        this.syncOwner = syncOwner;
        this.host = host;
        edits = new(host);
        _editor = new(host, edits, RenderModelsSettings);
    }

    public void Open(DesktopSettingsPage page)
    {
        _page = page;
        RenderModelsSettings();
    }

    public void Detach()
    {
        ++rendering;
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

    private Control DefaultModelsGroup(IModelSelection view)
    {
        var origin = _page;
        var enabled = view.Enabled;
        var names = view.Names;

        var defaultRows = new List<Control>();
        if (enabled.Count == 0)
            defaultRows.Add(DesktopSettingsPage.Empty("SettingsModelsEmpty", UiText.Get("No models enabled"), "", RoundedIcons.Layers, minHeight: 66));
        else
        {
            var chosen = enabled.FirstOrDefault(reference => reference == view.Active);
            defaultRows.Add(DesktopSettingsPage.Row("SettingsModelDefault",
                chosen is null ? UiText.Get("Select Default Model") : names.Alias(chosen),
                chosen?.Provider ?? "", chosen is null ? RoundedIcons.Layers : ProviderIcons.For(chosen.Provider),
                () =>
                {
                    if (origin == _page && defaultRows[0].IsLoaded) _ = OpenDefaultModelPickerAsync(view);
                }));
        }
        return DesktopSettingsPage.Group("Default Model", defaultRows.ToArray());
    }

    private void RenderModelsSettings()
    {
        if (_page == null || !host.IsCurrent(_page)) return;
        var page = _page;
        long frame = ++rendering;
        var body = page.Body;
        var previous = body.GetVisualDescendants().OfType<MaterialSyncButton>().FirstOrDefault()?.Progress;
        body.Children.Clear();
        var view = catalog.ReadSelection();
        var providers = view.Providers;
        var enabled = view.Enabled;
        var enabledKeys = enabled.Select(reference => reference.Prefixed).ToHashSet(StringComparer.Ordinal);
        var fetched = view.Fetched;
        var names = view.Names;
        body.Children.Add(DefaultModelsGroup(view));

        var customRows = new List<Control>();
        var customGroups = providers.Where(provider => provider.Models.Count > 0).ToList();
        foreach (var provider in customGroups)
        {
            string key = "manual:" + provider.Name;
            AddModelGroup(customRows, key, provider, provider.Models.Order(StringComparer.OrdinalIgnoreCase).ToArray(), enabledKeys, false, view, "Custom");
        }
        if (customGroups.Count == 0)
            customRows.Insert(0, DesktopSettingsPage.Empty("SettingsModelsManualEmpty", UiText.Get("No custom models added"), "", RoundedIcons.Layers));
        customRows.Add(DesktopSettingsPage.Add("SettingsAddCustomModel", UiText.Get("Add Custom Model"), () =>
        {
            if (frame == rendering) _ = _editor.OpenCustomModelDialogAsync(page, view);
        }));
        body.Children.Add(DesktopSettingsPage.Group("Custom Models", customRows.ToArray()));

        var sync = new MaterialSyncButton("SettingsModelsSync", UiText.Get("Sync from All Providers"), UiText.Get("Syncing..."),
            UiText.Get("Fetch the latest model list for all configured APIs"), "ModelSyncSpinner", _syncingModels, host.ReducedMotion, previous);
        sync.Click += (_, _) => { if (frame == rendering && sync.IsLoaded) _ = SyncAllModelsAsync(sync, view); };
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
            AddModelGroup(fetchedRows, key, provider, models, enabledKeys, searchActive, view, "Fetched");
        }
        if (!any)
            fetchedRows.Add(DesktopSettingsPage.Empty("SettingsModelsFetchedEmpty",
                searchActive ? UiText.Get("No matching models") : UiText.Get("No fetched models"), "", RoundedIcons.Search));
        body.Children.Add(DesktopSettingsPage.Group("Fetched Models", fetchedRows.ToArray()));
    }

    private async Task SyncAllModelsAsync(MaterialSyncButton button, IModelSelection view)
    {
        if (_syncingModels || host.DialogOpen || _page is not { } origin || !host.IsCurrent(origin)) return;
        _syncingModels = true;
        button.SetSyncing(true);
        var synced = 0;
        var failures = new List<string>();
        try
        {
            var targets = await syncOwner.ReadAsync(view.ConfiguredProviders);
            if (targets.Count == 0)
            {
                if (host.IsCurrent(origin)) host.Notice(UiText.Get("Configure a provider before syncing."));
                return;
            }
            foreach (var name in targets)
            {
                if (syncOwner.Stopped) return;
                try
                {
                    var outcome = await syncOwner.FetchAsync(name, view);
                    if (outcome.Models is not null) synced++;
                    else failures.Add(name + ": " + outcome.Error);
                }
                catch (Exception error) { failures.Add(name + ": " + error.GetType().Name); }
                if (!syncOwner.Stopped) host.ModelsChanged();
            }
        }
        catch (OperationCanceledException) when (syncOwner.Stopped) { return; }
        catch (Exception error) { failures.Add(error.GetType().Name); }
        finally
        {
            _syncingModels = false;
            if (!syncOwner.Stopped) RenderModelsSettings();
        }
        if (syncOwner.Stopped) return;
        if (_page != origin || !host.IsCurrent(origin)) return;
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
        HashSet<string> enabledKeys, bool searchActive, IModelSelection view, string prefix)
    {
        long frame = rendering;
        bool expanded = _modelGroupExpanded.GetValueOrDefault(key);
        string Status() => UiText.Format(searchActive ? "%1$d enabled · %2$d matches" : "%1$d enabled · %2$d total",
            models.Count(model => enabledKeys.Contains(provider.Name + ":" + model)), models.Count);
        var arrow = new MaterialIcon { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        arrow.Bind(MaterialIcon.ForegroundProperty, arrow.GetResourceObservable("Muted"));
        DesktopModelGroup group = null!;
        var header = DesktopSettingsPage.Row("SettingsModelGroup" + SafeName(key), provider.Name, Status(),
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () =>
            {
                if (frame != rendering) return;
                _modelGroupExpanded[key] = expanded = !expanded;
                Update(true);
            }, arrow);
        group = new DesktopModelGroup(header, () =>
        {
            var block = new StackPanel();
            foreach (var model in models)
                block.Children.Add(BuildModelRow(provider, model, enabledKeys, view, prefix, frame, () =>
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
        IModelSelection view, string namePrefix, long frame, Action changed)
    {
        var reference = new DesktopModelReference(provider.Name, model);
        bool on = enabledKeys.Contains(reference.Prefixed);
        // Trailing controls like the phone: an Edit icon button (primary tint) plus a Checkbox.
        // Custom models edit their ID and alias; fetched models only rename (alias).
        var editGlyph = new MaterialIcon { Data = StreamGeometry.Parse(RoundedIcons.Edit), Width = 20, Height = 20 };
        editGlyph.Bind(MaterialIcon.ForegroundProperty, editGlyph.GetResourceObservable("Primary"));
        var edit = MaterialControls.IconButton(namePrefix + "Edit" + SafeName(reference.Prefixed), UiText.Format(namePrefix == "Custom" ? "Edit %1$s" : "Rename %1$s", model), editGlyph, 40);
        edit.Margin = new Thickness(4, 0);
        edit.Click += (_, e) => { e.Handled = true;
            if (frame != rendering || !edit.IsLoaded || _page is not { } origin || !host.IsCurrent(origin)) return;
            if (namePrefix == "Custom") _ = _editor.OpenCustomModelDialogAsync(origin, view, reference);
            else _ = _editor.OpenRenameModelDialogAsync(origin, view, provider, model); };
        var check = new MaterialCheckBox(compact: false, reduced: host.ReducedMotion) { Classes = { "modelCheck" }, Width = 48, Height = 48, IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(check, UiText.Format(on ? "Disable %1$s" : "Enable %1$s", provider.Name + " " + model));
        bool restoring = false;
        long revision = 0;
        void Present(bool selected)
        {
            if (selected) enabledKeys.Add(reference.Prefixed); else enabledKeys.Remove(reference.Prefixed);
            Avalonia.Automation.AutomationProperties.SetName(check, UiText.Format(selected ? "Disable %1$s" : "Enable %1$s", provider.Name + " " + model));
            changed();
        }
        check.IsCheckedChanged += async (_, _) =>
        {
            if (restoring || frame != rendering || !check.IsLoaded || _page is not { } origin || !host.IsCurrent(origin)) return;
            bool selected = check.IsChecked == true;
            long request = ++revision;
            Present(selected);
            ModelToggleResult result;
            try { result = await edits.CommitAsync(() => view.SetEnabled(reference, selected)); }
            catch (Exception error)
            {
                if (request != revision || frame != rendering || !host.IsCurrent(origin) || !check.IsLoaded) return;
                restoring = true;
                try
                {
                    check.IsChecked = on;
                    Present(on);
                }
                finally { restoring = false; }
                host.Notice(UiText.Detail(UiText.Get("Could not save"), UiText.Get(error.Message)));
                if (error is InvalidOperationException) RenderModelsSettings();
                return;
            }
            on = selected;
            if (host.Closing) return;
            host.ModelsChanged();
            if (request != revision) return;
            if (frame != rendering || !host.IsCurrent(origin) || !check.IsLoaded)
            {
                RefreshRebuiltPage();
                return;
            }
            if (result.Selected is { } next)
                host.Notice(UiText.Format("Using %1$s", view.Names.Label(next)));
            else if (result.Unavailable)
                host.Notice(UiText.Detail(UiText.Get("Could not use this model"), UiText.Get("Configure the provider and enable this model first.")));
            // Keep the input target, focus, ripple and check animation mounted.
            if (_page is { } page && host.IsCurrent(page) && page.Body.Children.Count > 0)
                page.Body.Children[0] = DefaultModelsGroup(catalog.ReadSelection());
        };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(edit); trailing.Children.Add(check);
        var row = DesktopSettingsPage.Row(namePrefix + "Model" + SafeName(provider.Name + model),
            view.Names.Alias(reference), view.Names.ApiName(model), null, () => { }, trailing);
        row.CornerRadius = default;
        return row;
    }

    private void RefreshRebuiltPage()
    {
        if (_page == null || !host.IsCurrent(_page)) return;
        var focused = _modelSearchInput is { IsFocused: true } ? _modelSearchInput : null;
        RenderModelsSettings();
        if (focused == null || _modelSearchInput == null) return;
        _modelSearchInput.Focus();
        _modelSearchInput.SelectionStart = focused.SelectionStart;
        _modelSearchInput.SelectionEnd = focused.SelectionEnd;
    }

    private async Task OpenDefaultModelPickerAsync(IModelSelection view)
    {
        if (host.DialogOpen || _page is not { } origin || !host.IsCurrent(origin)) return;
        var enabled = view.Enabled;
        if (enabled.Count == 0) return;
        var names = view.Names;
        var dialog = new MaterialPageDialog(UiText.Get("Select Default Model"), host.ReducedMotion);
        var options = new StackPanel { Name = "DefaultModelOptions", HorizontalAlignment = HorizontalAlignment.Stretch };
        string? notice = null;
        foreach (var reference in enabled)
        {
            bool selected = reference == view.Active;
            var labels = MaterialModelChoice.Labels(names, reference.Prefixed, selected, "");
            var radio = new MaterialRadioButton { Name = "DefaultModelChoice" + SafeName(reference.Prefixed), GroupName = "default-model",
                HorizontalAlignment = HorizontalAlignment.Stretch, IsChecked = selected,
                Content = labels, Padding = new Thickness(0, 8) };
            radio.IsCheckedChanged += async (_, _) =>
            {
                if (radio.IsChecked != true || !radio.IsLoaded || !dialog.Section.IsHitTestVisible ||
                    _page != origin || !host.IsCurrent(origin)) return;
                if (!dialog.CanDismiss) return;
                notice = UiText.Format("Using %1$s", view.Names.Label(reference));
                await edits.SaveAsync(origin, dialog, () => view.SelectDefault(reference), "picked", error =>
                {
                    notice = UiText.Detail(UiText.Get("Could not use this model"), UiText.Get(error.Message));
                    dialog.Dismiss("picked");
                });
            };
            options.Children.Add(radio);
        }
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, host.ClientHeight - 240),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var close = MaterialControls.DialogAction("Close", "CloseDefaultModel"); close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        if (await host.ShowAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)) == "picked"
            && _page == origin && host.IsCurrent(origin))
        {
            if (notice != null) host.Notice(notice);
            RenderModelsSettings();
        }
    }
}
