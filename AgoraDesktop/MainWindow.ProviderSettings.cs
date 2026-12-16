using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Provider catalog management: the list page, the full-page provider editor, the add-provider picker
// and the wiring that turns a chosen model into the live OpenAiChatConfiguration. Modeled on the
// phone's SettingsProviderPage / ProviderRemoteEditor / ProviderAddPage: editing is a page, not a dialog.
public partial class MainWindow
{
    private const string ProviderMoveUpIcon = RoundedIcons.ArrowUpward;
    private const string ProviderMoveDownIcon = RoundedIcons.ArrowDownward;
    private const string SearchIcon = RoundedIcons.Search;
    private const string ChevronUpIcon = RoundedIcons.KeyboardArrowUp;
    private const string ChevronDownIcon = RoundedIcons.KeyboardArrowDown;
    private const string ClearIcon = RoundedIcons.Clear;

    // ---------------------------------------------------------------- providers page

    private void RenderProvidersSettings()
    {
        if (_settingsPage is null || _settingsDestination != "provider") return;
        var body = _settingsPage.Body;
        body.Children.Clear();
        var providers = _runtime.ReadProviders();
        var rows = new List<Control>();
        if (providers.Count == 0)
            rows.Add(DesktopSettingsPage.Empty("SettingsProviderEmpty", "No Providers yet", "", ProviderIcon));
        for (int i = 0; i < providers.Count; i++)
            rows.Add(BuildProviderRow(providers[i], i, providers.Count));
        rows.Add(DesktopSettingsPage.Add("SettingsAddProvider", "Add Provider", OpenProviderAddPage));
        // Unlike the phone this page carries no Local Models group: the desktop has no local runner.
        body.Children.Add(DesktopSettingsPage.Group("Providers", rows.ToArray()));
    }

    private Button BuildProviderRow(DesktopProviderInfo provider, int index, int count)
    {
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        if (!provider.BuiltIn)
        {
            var badgeText = new TextBlock { Text = ProviderProtocolNames.Label(provider.Protocol), FontSize = 11, LineHeight = 14, FontWeight = FontWeight.Medium };
            var badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), VerticalAlignment = VerticalAlignment.Center, Child = badgeText };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("PrimaryContainer"));
            badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("OnPrimaryContainer"));
            trailing.Children.Add(badge);
        }
        var more = SettingsControls.More("Provider options");
        more.Click += (_, e) => { e.Handled = true; OpenProviderMenu(provider, index, count, more); };
        trailing.Children.Add(more);

        var status = _runtime.ProviderStatus(provider);
        var row = DesktopSettingsPage.Row("SettingsProvider" + SafeName(provider.Name), provider.Name, status.Summary,
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () => OpenProviderEditor(provider), trailing);
        if (!status.Configured)
        {
            var icon = (WebIcon)((Grid)row.Content!).Children[0];
            icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("EmptyIconInk"));
        }
        row.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsRightButtonPressed) { OpenProviderMenu(provider, index, count, row); e.Handled = true; }
        }, RoutingStrategies.Bubble);
        return row;
    }

    private void OpenProviderMenu(DesktopProviderInfo provider, int index, int count, Control anchor)
    {
        if (_moreMenu is not null || _pageDialog is not null) return;
        var entries = new List<WebMenuItem>
        {
            new("ProviderEdit", "Edit", RoundedIcons.Edit, () => OpenProviderEditor(provider)),
            new("ProviderMoveUp", "Move up", ProviderMoveUpIcon, () => MoveProvider(provider, -1), index > 0),
            new("ProviderMoveDown", "Move down", ProviderMoveDownIcon, () => MoveProvider(provider, 1), index < count - 1)
        };
        if (provider.BuiltIn)
            entries.Add(new("ProviderRemove", "Remove", DeleteGeometry, () => _ = DeleteProviderAsync(provider), Destructive: true));
        else
            entries.Add(new("ProviderDelete", "Delete", DeleteGeometry, () => _ = DeleteProviderAsync(provider), Destructive: true));
        OpenMessageMenu(anchor, entries);
    }

    private void MoveProvider(DesktopProviderInfo provider, int delta)
    {
        var names = _runtime.ReadProviders().Select(entry => entry.Name).ToList();
        int index = names.FindIndex(name => string.Equals(name, provider.Name, StringComparison.Ordinal));
        int target = index + delta;
        if (index < 0 || target < 0 || target >= names.Count) return;
        (names[index], names[target]) = (names[target], names[index]);
        _runtime.ReorderProviders(names);
        RenderProvidersSettings();
    }

    // ---------------------------------------------------------------- add-provider picker (full page, ProviderAddPage.kt)

    private TextBox? _addProviderSearchInput;

    private void OpenProviderAddPage()
    {
        if (_settingsNavigation is null || _pageDialog is not null) return;
        var page = new DesktopSettingsPage("Add Provider", () => NavigateSettings("provider"), () => ReducedMotion);
        var existing = _runtime.ReadProviders().Select(provider => provider.Name).ToHashSet(StringComparer.Ordinal);
        string query = "";
        void Rebuild()
        {
            page.Body.Children.Clear();
            var input = new TextBox { Name = "SettingsAddSearch", Text = query, PlaceholderText = "Search Providers",
                FontSize = 14, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
                MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
            var searchIcon = new WebIcon { Width = 20, Height = 20, Data = StreamGeometry.Parse(SearchIcon), VerticalAlignment = VerticalAlignment.Center };
            searchIcon.Bind(WebIcon.ForegroundProperty, searchIcon.GetResourceObservable("Muted"));
            var searchGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,16,*,Auto") };
            searchGrid.Children.Add(searchIcon); Grid.SetColumn(input, 2); searchGrid.Children.Add(input);
            if (query.Length > 0)
            {
                var clear = SettingsControls.Action(ClearIcon, "Clear Model Search");
                clear.Width = clear.Height = 32;
                clear.VerticalAlignment = VerticalAlignment.Center;
                clear.Click += (_, e) => { e.Handled = true; input.Text = ""; };
                Grid.SetColumn(clear, 3); searchGrid.Children.Add(clear);
            }
            var searchCard = new Border { Padding = new Thickness(16, 10), CornerRadius = new CornerRadius(24), Child = searchGrid };
            searchCard.Bind(Border.BackgroundProperty, searchCard.GetResourceObservable("Tonal1"));
            _addProviderSearchInput = input;
            input.TextChanged += (_, _) =>
            {
                string text = input.Text ?? "";
                if (string.Equals(text, query, StringComparison.Ordinal)) return;
                query = text;
                Rebuild();
                FocusEnd(_addProviderSearchInput);
            };
            page.Body.Children.Add(searchCard);
            page.Body.Children.Add(DesktopSettingsPage.Group("Custom Providers",
                DesktopSettingsPage.Row("SettingsAddCustomProvider", "Custom Provider",
                    "OpenAI, Anthropic or Google compatible endpoint", SettingsControls.AddIcon,
                    () => OpenProviderEditor())));
            var builtInRows = new List<Control>();
            foreach (var option in _runtime.ReadBuiltInProviderOptions())
            {
                if (query.Length > 0 && !option.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                bool added = existing.Contains(option.Name);
                var summary = added ? "Added" : _runtime.GetProvider(option.Name) is { } listed ? _runtime.ProviderStatus(listed).Summary : "Not configured";
                var row = DesktopSettingsPage.Row("SettingsAddBuiltIn" + SafeName(option.Name), option.Name, summary, ProviderIcons.For(option.Name),
                    () => OpenProviderEditor(builtIn: option));
                if (added)
                {
                    row.IsHitTestVisible = false; row.Focusable = false;
                    var grid = (Grid)row.Content!;
                    var icon = (WebIcon)grid.Children[0];
                    icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("EmptyIconInk"));
                    var labels = (StackPanel)grid.Children[1];
                    labels.Children[0].Bind(TextBlock.ForegroundProperty, labels.Children[0].GetResourceObservable("Muted"));
                    labels.Children[1].Bind(TextBlock.ForegroundProperty, labels.Children[1].GetResourceObservable("PlaceholderInk"));
                }
                builtInRows.Add(row);
            }
            // The phone's no-match row is a single plain line without a leading icon, at least 64dp tall.
            if (builtInRows.Count == 0)
            {
                var heading = new TextBlock { Text = "No matching Providers", FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium };
                heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("Muted"));
                var noMatch = new Button { Name = "SettingsAddNoMatch", Content = heading, Padding = new Thickness(16, 12, 16, 12),
                    MinHeight = 64, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Center, Classes = { "preview" }, IsHitTestVisible = false, Focusable = false };
                noMatch.Bind(Button.BackgroundProperty, noMatch.GetResourceObservable("Tonal1"));
                builtInRows.Add(noMatch);
            }
            page.Body.Children.Add(DesktopSettingsPage.Group("Built-in Providers", builtInRows.ToArray()));
        }
        Rebuild();
        _settingsDestination = "provider-add";
        _settingsPage = page;
        _settingsNavigation.Navigate(page, true);
    }

    /// <summary>Returns keyboard focus to a rebuilt input (search fields re-render on every keystroke).</summary>
    private static void FocusEnd(TextBox? input)
    {
        if (input is null) return;
        input.Focus();
        int end = input.Text?.Length ?? 0;
        input.SelectionStart = end;
        input.SelectionEnd = end;
    }

    // ---------------------------------------------------------------- provider editor (full page, ProviderRemoteEditor.kt)

    private DesktopProviderEditor? _providerEditor;

    private void OpenProviderEditor(DesktopProviderInfo? source = null, DesktopProviderOption? builtIn = null)
    {
        if (_settingsNavigation is null || _pageDialog is not null) return;
        IReadOnlyList<DesktopProviderKeyEntry> storedKeys = [];
        string? activeKeyId = null;
        if (source is not null)
        {
            try { (storedKeys, activeKeyId) = _runtime.ReadProviderKeyState(source.Name); }
            catch (System.ComponentModel.Win32Exception) { Notice("Could not open the credential store."); return; }
        }
        var editor = new DesktopProviderEditor(source, builtIn, ReducedMotion,
            () => _ = LeaveProviderEditorAsync(),
            draft => SaveProviderDraft(source, draft),
            (anchor, actions) => OpenMessageMenu(anchor, actions),
            (dialog, focus) => OpenPageDialogAsync(dialog, focus),
            storedKeys, activeKeyId);
        _providerEditor = editor;
        _settingsDestination = "provider-editor";
        _settingsPage = editor.Page;
        _settingsNavigation.Navigate(editor.Page, true);
    }

    private string? SaveProviderDraft(DesktopProviderInfo? source, DesktopProviderDraft draft)
    {
        try
        {
            _runtime.SaveProviderDraft(source?.Name,
                new DesktopProviderInfo(draft.Name, draft.Protocol, draft.BaseUrl, draft.BuiltIn, []),
                [.. draft.Keys.Select(key => new DesktopProviderKeyEntry(key.Id, key.Name, key.Key))], draft.ActiveKeyId);
            RefreshProviderControls();
            _providerEditor = null;
            NavigateSettings("provider");
            return null;
        }
        catch (Exception failure)
        {
            return failure is InvalidOperationException or ArgumentException ? failure.Message : "Could not save: " + failure.GetType().Name;
        }
    }

    private async Task LeaveProviderEditorAsync()
    {
        var editor = _providerEditor;
        if (editor is null || _pageDialog is not null || _moreMenu is not null) return;
        if (editor.IsDirty)
        {
            var dialog = new WebPageDialog("Discard Changes?", ReducedMotion);
            dialog.Section.Children.Add(new TextBlock { Text = "Your changes have not been saved.", FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
            var cancel = PageDialogAction("Cancel", "CancelProviderDiscard"); var discard = PageDialogAction("Discard", "ConfirmProviderDiscard");
            discard.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss(); discard.Click += (_, _) => dialog.Dismiss("discard");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(discard); dialog.Section.Children.Add(dialog.Footer);
            if (await OpenPageDialogAsync(dialog, cancel) != "discard") return;
        }
        if (!ReferenceEquals(_providerEditor, editor)) return;
        _providerEditor = null;
        NavigateSettings("provider");
    }

    private async Task DeleteProviderAsync(DesktopProviderInfo provider)
    {
        if (_pageDialog is not null) return;
        bool builtIn = provider.BuiltIn;
        var dialog = new WebPageDialog(builtIn ? "Remove Provider?" : "Delete Provider?", ReducedMotion);
        var text = new TextBlock { Text = "Remove '" + provider.Name + "'? Its stored API key is deleted and its models stop working. This cannot be undone.",
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var cancel = PageDialogAction("Cancel", "CancelProviderDelete");
        var confirm = PageDialogAction(builtIn ? "Remove" : "Delete", "ConfirmProviderDelete");
        confirm.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            try { _runtime.DeleteProvider(provider.Name); RefreshProviderControls(); dialog.Dismiss("deleted"); }
            catch (Exception failure) { text.Text = failure.Message; }
        };
        dialog.Section.Children.Add(text);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, cancel) == "deleted") RenderProvidersSettings();
    }

    // ---------------------------------------------------------------- models page (three sections, SettingsModelsPage.kt)

    private static readonly HttpClient ModelSyncHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly System.Threading.CancellationTokenSource _modelSyncStop = new();
    private bool _syncingModels;
    private string _modelSearchQuery = "";
    private TextBox? _modelSearchInput;
    // Expansion state of the provider group headers, keyed "manual:<provider>" / "auto:<provider>".
    private readonly Dictionary<string, bool> _modelGroupExpanded = new(StringComparer.Ordinal);

    private void RenderModelsSettings()
    {
        if (_settingsPage is null || _settingsDestination != "models") return;
        var body = _settingsPage.Body;
        body.Children.Clear();
        var providers = _runtime.ReadProviders();
        var enabled = _runtime.ReadEnabledModels();
        var enabledKeys = enabled.Select(reference => reference.Prefixed).ToHashSet(StringComparer.Ordinal);
        var fetched = _runtime.ReadFetchedModels();
        var aliases = _runtime.ReadModelAliases();
        var (activeProvider, activeModel) = ReadActiveSelection();

        var defaultRows = new List<Control>();
        if (enabled.Count == 0)
            defaultRows.Add(DesktopSettingsPage.Empty("SettingsModelsEmpty", "No models enabled", "", ModelIcon, minHeight: 66));
        else
        {
            var chosen = enabled.FirstOrDefault(reference => string.Equals(reference.Provider, activeProvider, StringComparison.Ordinal)
                && string.Equals(reference.Model, activeModel, StringComparison.Ordinal));
            defaultRows.Add(DesktopSettingsPage.Row("SettingsModelDefault",
                chosen is null ? "Select Default Model" : ModelDisplayName(aliases, chosen.Provider, chosen.Model),
                chosen?.Provider ?? "", chosen is null ? ModelIcon : ProviderIcons.For(chosen.Provider),
                () => _ = OpenDefaultModelPickerAsync()));
        }
        body.Children.Add(DesktopSettingsPage.Group("Default Model", defaultRows.ToArray()));

        var customRows = new List<Control>();
        var customGroups = providers.Where(provider => provider.Models.Count > 0).ToList();
        foreach (var provider in customGroups)
        {
            string key = "manual:" + provider.Name;
            AddModelGroup(customRows, key, provider, provider.Models, enabledKeys, false, aliases, "Custom");
        }
        if (customGroups.Count == 0)
            customRows.Insert(0, DesktopSettingsPage.Empty("SettingsModelsManualEmpty", "No custom models added", "", ModelIcon));
        customRows.Add(DesktopSettingsPage.Add("SettingsAddCustomModel", "Add Custom Model", () => _ = OpenCustomModelDialogAsync()));
        body.Children.Add(DesktopSettingsPage.Group("Custom Models", customRows.ToArray()));

        var fetchedRows = new List<Control> { BuildSyncRow(), BuildModelSearchField() };
        string query = _modelSearchQuery.Trim();
        bool searchActive = query.Length > 0;
        bool any = false;
        foreach (var provider in providers.Where(provider => fetched.TryGetValue(provider.Name, out _)))
        {
            var models = fetched[provider.Name].Where(model => !searchActive
                || model.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (models.Count == 0) continue;
            any = true;
            string key = "auto:" + provider.Name;
            // A provider that first appears while a search is active joins expanded, like the phone.
            if (!_modelGroupExpanded.ContainsKey(key)) _modelGroupExpanded[key] = searchActive;
            AddModelGroup(fetchedRows, key, provider, models, enabledKeys, searchActive, aliases, "Fetched");
        }
        if (!any)
            fetchedRows.Add(DesktopSettingsPage.Empty("SettingsModelsFetchedEmpty",
                searchActive ? "No matching models" : "No fetched models", "", SearchIcon));
        body.Children.Add(DesktopSettingsPage.Group("Fetched Models", fetchedRows.ToArray()));
    }

    private static string ModelDisplayName(IReadOnlyDictionary<string, string> aliases, string provider, string model) =>
        aliases.TryGetValue(provider + ":" + model, out var alias) && alias.Length > 0 ? alias : model;

    private Control BuildSyncRow()
    {
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = _syncingModels ? "Syncing..." : "Sync from All Providers",
            FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium });
        var description = new TextBlock { Text = "Fetch the latest model list for all configured APIs",
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        description.Bind(TextBlock.ForegroundProperty, description.GetResourceObservable("Muted"));
        labels.Children.Add(description);
        // The phone crossfades the leading Refresh icon into a CircularProgressIndicator while syncing.
        Control leading;
        if (_syncingModels)
        {
            leading = new WebCircularProgress(24, 2.5, ReducedMotion) { VerticalAlignment = VerticalAlignment.Center };
            leading.Bind(WebCircularProgress.ForegroundProperty, leading.GetResourceObservable("Primary"));
        }
        else
        {
            leading = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(SettingsControls.RefreshIcon), VerticalAlignment = VerticalAlignment.Center };
            leading.Bind(WebIcon.ForegroundProperty, leading.GetResourceObservable("Primary"));
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        grid.Children.Add(leading); Grid.SetColumn(labels, 2); grid.Children.Add(labels);
        var row = new Button { Name = "SettingsModelsSync", Content = grid, Padding = new Thickness(16, 12, 16, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Classes = { "preview" }, IsEnabled = !_syncingModels };
        row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        Avalonia.Automation.AutomationProperties.SetName(row, "Sync from All Providers");
        row.Click += (_, _) => _ = SyncAllModelsAsync();
        return row;
    }

    private async Task SyncAllModelsAsync()
    {
        if (_syncingModels || _pageDialog is not null) return;
        var targets = _runtime.ReadProviders().Where(p => _runtime.ProviderStatus(p).Configured).Select(p => p.Name).ToList();
        if (targets.Count == 0) { Notice("Configure a provider before syncing."); return; }
        _syncingModels = true;
        RenderModelsSettings();
        var synced = 0;
        var failures = new List<string>();
        try
        {
            foreach (var name in targets)
            {
                if (_windowClosed) return;
                try
                {
                    var outcome = await _runtime.SyncProviderModelsAsync(name, ModelSyncHttp, _modelSyncStop.Token);
                    if (outcome.Models is not null) synced++;
                    else failures.Add(name + ": " + outcome.Error);
                }
                catch (Exception error) { failures.Add(name + ": " + error.GetType().Name); }
                RefreshProviderControls();
            }
        }
        finally { _syncingModels = false; }
        if (_windowClosed) return;
        RenderModelsSettings();
        Notice(failures.Count == 0 ? "Synced " + synced + " provider" + (synced == 1 ? "" : "s") + "."
            : "Synced " + synced + ". Failed: " + string.Join("; ", failures));
    }

    private Control BuildModelSearchField()
    {
        var input = new TextBox { Name = "SettingsModelSearch", Text = _modelSearchQuery, PlaceholderText = "Search models…",
            FontSize = 14, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
            MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        var icon = new WebIcon { Width = 20, Height = 20, Data = StreamGeometry.Parse(SearchIcon), VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Muted"));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,16,*,Auto") };
        grid.Children.Add(icon); Grid.SetColumn(input, 2); grid.Children.Add(input);
        if (_modelSearchQuery.Length > 0)
        {
            var clear = SettingsControls.Action(ClearIcon, "Clear Model Search");
            clear.Width = clear.Height = 32;
            clear.VerticalAlignment = VerticalAlignment.Center;
            clear.Click += (_, e) => { e.Handled = true; input.Text = ""; };
            Grid.SetColumn(clear, 3); grid.Children.Add(clear);
        }
        var border = new Border { Padding = new Thickness(16, 10), Child = grid };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Tonal1"));
        _modelSearchInput = input;
        input.TextChanged += (_, _) =>
        {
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
        HashSet<string> enabledKeys, bool searchActive, IReadOnlyDictionary<string, string> aliases, string prefix)
    {
        bool expanded = _modelGroupExpanded.GetValueOrDefault(key);
        int enabledCount = models.Count(model => enabledKeys.Contains(provider.Name + ":" + model));
        string status = $"{enabledCount} enabled · {models.Count} " + (searchActive ? "matches" : "total");
        var arrow = new WebIcon { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        arrow.Bind(WebIcon.ForegroundProperty, arrow.GetResourceObservable("Muted"));
        var group = new StackPanel();
        DesktopSettingsReveal? reveal = null;
        var header = DesktopSettingsPage.Row("SettingsModelGroup" + SafeName(key), provider.Name, status,
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () =>
            {
                _modelGroupExpanded[key] = expanded = !expanded;
                Update(true);
            }, arrow);
        group.Children.Add(header);
        rows.Add(group);
        Update(false);

        void Update(bool animate)
        {
            arrow.Data = StreamGeometry.Parse(expanded ? ChevronUpIcon : ChevronDownIcon);
            if (expanded && reveal is null)
            {
                var block = new StackPanel { Spacing = 2, Margin = new Thickness(0, 2, 0, 0) };
                foreach (var model in models)
                    block.Children.Add(BuildModelRow(provider, model, enabledKeys, aliases, prefix));
                reveal = new DesktopSettingsReveal(block, !animate, ReducedMotion, vertical: true) { Name = "ModelBlock" + SafeName(key) };
                group.Children.Add(reveal);
            }
            reveal?.SetExpanded(expanded);
        }
    }

    private Control BuildModelRow(DesktopProviderInfo provider, string model, HashSet<string> enabledKeys,
        IReadOnlyDictionary<string, string> aliases, string namePrefix)
    {
        var reference = new DesktopModelReference(provider.Name, model);
        bool on = enabledKeys.Contains(reference.Prefixed);
        // Trailing controls like the phone: an Edit icon button (primary tint) plus a Checkbox.
        // Custom models edit their ID and alias; fetched models only rename (alias).
        var editGlyph = new WebIcon { Data = StreamGeometry.Parse(RoundedIcons.Edit), Width = 20, Height = 20 };
        editGlyph.Bind(WebIcon.ForegroundProperty, editGlyph.GetResourceObservable("Primary"));
        var edit = MaterialControls.IconButton(null, (namePrefix == "Custom" ? "Edit " : "Rename ") + model, editGlyph, 40);
        edit.Margin = new Thickness(4, 0);
        edit.Click += (_, e) => { e.Handled = true;
            if (namePrefix == "Custom") _ = OpenEditCustomModelDialogAsync(provider, model);
            else _ = OpenRenameModelDialogAsync(provider, model); };
        var check = new CheckBox { Classes = { "modelCheck" }, Width = 48, Height = 48, IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(check, (on ? "Disable " : "Enable ") + provider.Name + " " + model);
        check.IsCheckedChanged += (_, _) => ToggleEnabledModel(provider, model, check.IsChecked == true);
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(edit); trailing.Children.Add(check);
        // The phone's supporting line is the API model name, kept distinct from the headline by its
        // alias inference; the desktop shows the provider name there instead so a model without an
        // alias never renders the same string twice.
        var row = DesktopSettingsPage.Row(namePrefix + "Model" + SafeName(provider.Name + model),
            ModelDisplayName(aliases, provider.Name, model), provider.Name, null, () => { }, trailing);
        row.CornerRadius = new CornerRadius(5);
        return row;
    }

    private void ToggleEnabledModel(DesktopProviderInfo provider, string model, bool enable)
    {
        var enabled = _runtime.ReadEnabledModels().ToList();
        var reference = new DesktopModelReference(provider.Name, model);
        if (enable) { if (!enabled.Contains(reference)) enabled.Add(reference); }
        else enabled.RemoveAll(existing => existing.Prefixed == reference.Prefixed);
        var (activeProvider, activeModel) = ReadActiveSelection();
        _runtime.SetEnabledModels(enabled);
        RefreshProviderControls();
        if (enable && activeProvider.Length == 0)
            ApplyProviderModel(provider, model);
        else if (!enable && string.Equals(activeProvider, provider.Name, StringComparison.Ordinal)
            && string.Equals(activeModel, model, StringComparison.Ordinal))
        {
            if (enabled.Count > 0 && _runtime.GetProvider(enabled[0].Provider) is { } next)
                ApplyProviderModel(next, enabled[0].Model);
        }
        RenderModelsSettings();
    }

    private async Task OpenDefaultModelPickerAsync()
    {
        if (_pageDialog is not null) return;
        var enabled = _runtime.ReadEnabledModels();
        if (enabled.Count == 0) return;
        var (activeProvider, activeModel) = ReadActiveSelection();
        var aliases = _runtime.ReadModelAliases();
        var dialog = new WebPageDialog("Select Default Model", ReducedMotion);
        var options = new StackPanel { Name = "DefaultModelOptions" };
        DesktopModelReference? picked = null;
        foreach (var reference in enabled)
        {
            bool selected = string.Equals(reference.Provider, activeProvider, StringComparison.Ordinal)
                && string.Equals(reference.Model, activeModel, StringComparison.Ordinal);
            var labels = new StackPanel { Spacing = 3 };
            var title = new TextBlock { Text = ModelDisplayName(aliases, reference.Provider, reference.Model), FontSize = 15, LineHeight = 22,
                FontWeight = selected ? FontWeight.Bold : FontWeight.Medium };
            title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
            var supporting = new TextBlock { Text = reference.Provider, FontSize = 13, LineHeight = 18 };
            supporting.Bind(TextBlock.ForegroundProperty, supporting.GetResourceObservable("Muted"));
            labels.Children.Add(title); labels.Children.Add(supporting);
            var radio = new RadioButton { Name = "DefaultModelChoice" + SafeName(reference.Prefixed), GroupName = "default-model",
                IsChecked = selected,
                Classes = { "interactionChoice" }, Content = labels, Padding = new Thickness(0, 8) };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) { picked = reference; dialog.Dismiss("picked"); } };
            options.Children.Add(radio);
        }
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, ClientSize.Height - 240),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var close = PageDialogAction("Close", "CloseDefaultModel"); close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)) == "picked"
            && picked is { } choice && _runtime.GetProvider(choice.Provider) is { } provider)
        {
            ApplyProviderModel(provider, choice.Model);
            RenderModelsSettings();
        }
    }

    private async Task OpenCustomModelDialogAsync()
    {
        if (_pageDialog is not null) return;
        var providers = _runtime.ReadProviders();
        if (providers.Count == 0) { Notice("Add a provider before adding a custom model."); return; }
        var dialog = new WebPageDialog("Add Custom Model", ReducedMotion);
        var heading = new TextBlock { Text = "Provider", FontSize = 13, LineHeight = 18 };
        heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("Muted"));
        var options = new StackPanel { Name = "CustomModelProviders" };
        DesktopProviderInfo chosen = providers[0];
        foreach (var provider in providers)
        {
            var radio = new RadioButton { Name = "CustomModelProvider" + SafeName(provider.Name), GroupName = "custom-model-provider",
                IsChecked = ReferenceEquals(provider, providers[0]), Classes = { "interactionChoice" },
                Content = new TextBlock { Text = provider.Name, FontSize = 14, LineHeight = 20 } };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) chosen = provider; };
            options.Children.Add(radio);
        }
        var modelInput = new TextBox { Name = "CustomModelId", Classes = { "materialField" }, PlaceholderText = "Model ID, for example gpt-4o",
            FontSize = 14, Padding = new Thickness(16), MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        var aliasInput = new TextBox { Name = "CustomModelAlias", Classes = { "materialField" }, PlaceholderText = "Optional display name",
            FontSize = 14, Padding = new Thickness(16), MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        var error = ProviderDialogError();
        var fields = new StackPanel { Spacing = 16 };
        fields.Children.Add(heading);
        fields.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(96, ClientSize.Height - 420),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        fields.Children.Add(new WebOutlinedField("Model ID", modelInput));
        fields.Children.Add(new WebOutlinedField("Alias", aliasInput));
        fields.Children.Add(error);
        dialog.Section.Children.Add(fields);
        var cancel = PageDialogAction("Cancel", "CancelCustomModel"); cancel.Click += (_, _) => dialog.Dismiss();
        var add = PageDialogAction("Add", "ConfirmCustomModel");
        void Validate() => add.IsEnabled = !string.IsNullOrWhiteSpace(modelInput.Text);
        modelInput.TextChanging += (_, _) => Validate();
        add.Click += (_, _) =>
        {
            string model = (modelInput.Text ?? "").Trim();
            if (_runtime.GetProvider(chosen.Name) is not { } provider) { error.Text = "This provider no longer exists."; error.IsVisible = true; return; }
            if (provider.Models.Any(existing => string.Equals(existing, model, StringComparison.Ordinal)))
            { error.Text = "This model is already listed."; error.IsVisible = true; return; }
            _runtime.SetProviderModels(provider.Name, [.. provider.Models, model]);
            RefreshProviderControls();
            _runtime.SetModelAlias(new DesktopModelReference(provider.Name, model), aliasInput.Text);
            dialog.Dismiss("added");
        };
        Validate();
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(add); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, modelInput) == "added") RenderModelsSettings();
    }

    /// <summary>Edits a custom model's ID and alias, mirroring the phone's edit dialog; its footer
    /// also carries the Delete action that closes this dialog and hands over to the remove prompt.</summary>
    private async Task OpenEditCustomModelDialogAsync(DesktopProviderInfo provider, string model)
    {
        if (_pageDialog is not null) return;
        var current = _runtime.GetProvider(provider.Name);
        if (current is null) return;
        var reference = new DesktopModelReference(provider.Name, model);
        var aliases = _runtime.ReadModelAliases();
        string existingAlias = aliases.TryGetValue(reference.Prefixed, out var alias) ? alias : "";
        var dialog = new WebPageDialog("Edit Custom Model", ReducedMotion);
        var owner = new TextBlock { Text = provider.Name, FontSize = 13, LineHeight = 18 };
        owner.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("Muted"));
        var modelInput = new TextBox { Name = "CustomModelEditId", Classes = { "materialField" }, Text = model,
            FontSize = 14, Padding = new Thickness(16), MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        var aliasInput = new TextBox { Name = "CustomModelEditAlias", Classes = { "materialField" }, Text = existingAlias, PlaceholderText = model,
            FontSize = 14, Padding = new Thickness(16), MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        var error = ProviderDialogError();
        var fields = new StackPanel { Spacing = 16 };
        fields.Children.Add(owner);
        fields.Children.Add(new WebOutlinedField("Model ID", modelInput));
        fields.Children.Add(new WebOutlinedField("Alias", aliasInput));
        fields.Children.Add(error);
        dialog.Section.Children.Add(fields);
        var delete = PageDialogAction("Delete", "DeleteCustomModel");
        delete.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        delete.Click += (_, _) => dialog.Dismiss("delete");
        var cancel = PageDialogAction("Cancel", "CancelCustomModelEdit"); cancel.Click += (_, _) => dialog.Dismiss();
        var save = PageDialogAction("Save", "ConfirmCustomModelEdit");
        void Validate() => save.IsEnabled = !string.IsNullOrWhiteSpace(modelInput.Text);
        modelInput.TextChanging += (_, _) => Validate();
        save.Click += (_, _) =>
        {
            string newModel = (modelInput.Text ?? "").Trim();
            if (newModel.Length == 0) { error.Text = "Model ID is required."; error.IsVisible = true; return; }
            if (!string.Equals(newModel, model, StringComparison.Ordinal)
                && current.Models.Any(existing => string.Equals(existing, newModel, StringComparison.Ordinal)))
            { error.Text = "This model already exists"; error.IsVisible = true; return; }
            try
            {
                if (!string.Equals(newModel, model, StringComparison.Ordinal))
                {
                    var (activeProvider, activeModel) = ReadActiveSelection();
                    bool wasEnabled = _runtime.ReadEnabledModels().Any(existing => existing.Prefixed == reference.Prefixed);
                    // SetProviderModels prunes enabled entries that left the list, so re-add under the new ID.
                    _runtime.SetProviderModels(provider.Name,
                        [.. current.Models.Select(existing => string.Equals(existing, model, StringComparison.Ordinal) ? newModel : existing)]);
                    if (wasEnabled)
                    {
                        var enabled = _runtime.ReadEnabledModels().ToList();
                        enabled.Add(new DesktopModelReference(provider.Name, newModel));
                        _runtime.SetEnabledModels(enabled);
                    }
                    RefreshProviderControls();
                    if (string.Equals(activeProvider, provider.Name, StringComparison.Ordinal)
                        && string.Equals(activeModel, model, StringComparison.Ordinal))
                        ApplyProviderModel(current, newModel);
                    _runtime.SetModelAlias(reference, "");
                }
                _runtime.SetModelAlias(new DesktopModelReference(provider.Name, newModel), aliasInput.Text);
                RefreshProviderControls();
                dialog.Dismiss("saved");
            }
            catch (Exception failure) { error.Text = failure.Message; error.IsVisible = true; }
        };
        Validate();
        dialog.Footer.Children.Add(delete); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        var outcome = await OpenPageDialogAsync(dialog, modelInput);
        if (outcome == "saved") RenderModelsSettings();
        else if (outcome == "delete") await RemoveModelAsync(provider, model);
    }

    /// <summary>Renames a fetched model's display alias, like the phone's Rename Model dialog.</summary>
    private async Task OpenRenameModelDialogAsync(DesktopProviderInfo provider, string model)
    {
        if (_pageDialog is not null) return;
        var reference = new DesktopModelReference(provider.Name, model);
        var aliases = _runtime.ReadModelAliases();
        var dialog = new WebPageDialog("Rename Model", ReducedMotion);
        var current = new TextBlock { Text = "Current ID: " + model, FontSize = 12, LineHeight = 16 };
        current.Bind(TextBlock.ForegroundProperty, current.GetResourceObservable("Muted"));
        var aliasInput = new TextBox { Name = "RenameModelAlias", Classes = { "materialField" },
            Text = aliases.TryGetValue(reference.Prefixed, out var alias) ? alias : "", PlaceholderText = model,
            FontSize = 14, Padding = new Thickness(16), MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        dialog.Section.Children.Add(current);
        dialog.Section.Children.Add(new WebOutlinedField("Alias", aliasInput));
        var cancel = PageDialogAction("Cancel", "CancelRenameModel"); cancel.Click += (_, _) => dialog.Dismiss();
        var save = PageDialogAction("Save", "ConfirmRenameModel");
        save.Click += (_, _) => { _runtime.SetModelAlias(reference, aliasInput.Text); RefreshProviderControls(); dialog.Dismiss("saved"); };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, aliasInput) == "saved") RenderModelsSettings();
    }

    private async Task RemoveModelAsync(DesktopProviderInfo provider, string model)
    {
        if (_pageDialog is not null) return;
        var dialog = new WebPageDialog("Remove Custom Model?", ReducedMotion);
        var text = new TextBlock { Text = "Remove '" + model + "' from " + provider.Name + "? This cannot be undone.",
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var cancel = PageDialogAction("Cancel", "CancelModelRemove");
        var confirm = PageDialogAction("Remove", "ConfirmModelRemove");
        confirm.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            try
            {
                if (_runtime.GetProvider(provider.Name) is { } current)
                    _runtime.SetProviderModels(provider.Name,
                        [.. current.Models.Where(existing => !string.Equals(existing, model, StringComparison.Ordinal))]);
                RefreshProviderControls();
                dialog.Dismiss("removed");
            }
            catch (Exception failure) { text.Text = failure.Message; }
        };
        dialog.Section.Children.Add(text);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, cancel) == "removed") RenderModelsSettings();
    }

    // ---------------------------------------------------------------- live configuration wiring

    private (string Provider, string Model) ReadActiveSelection()
    {
        var root = _runtime.Settings.Read().Element;
        string provider = root.TryGetProperty("activeProvider", out var providerValue) && providerValue.ValueKind == JsonValueKind.String ? providerValue.GetString() ?? "" : "";
        string model = root.TryGetProperty("activeModel", out var modelValue) && modelValue.ValueKind == JsonValueKind.String ? modelValue.GetString() ?? "" : "";
        return (provider, model);
    }

    private void RefreshProviderControls()
    {
        RefreshChatModel(_graph?.Conversation.ModelId ?? _newChatModel);
        RefreshContextUsage();
        UpdateCommands();
    }

    private void ApplyProviderModel(DesktopProviderInfo provider, string model)
    {
        try
        {
            _runtime.SelectProviderModel(new(provider.Name, model));
            RefreshProviderControls();
            Notice("Using " + model);
        }
        catch (Exception error) { Notice("Could not use this model: " + error.Message); }
    }

    private void RestoreActiveProvider()
    {
        try { _runtime.RefreshProviderBindings(); }
        catch (Exception error) { Notice("Could not restore the model: " + error.GetType().Name); }
    }

    // ---------------------------------------------------------------- small helpers

    private TextBlock ProviderDialogError()
    {
        var error = new TextBlock { Name = "ProviderDialogError", FontSize = 13, LineHeight = 18, TextWrapping = TextWrapping.Wrap,
            IsVisible = false, Margin = new Thickness(0, 12, 0, 0) };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        return error;
    }

    private void ShowProviderDialogError(TextBlock error, Exception failure)
    {
        error.Text = failure is InvalidOperationException or ArgumentException ? failure.Message : "Could not save: " + failure.GetType().Name;
        error.IsVisible = true;
    }
}
