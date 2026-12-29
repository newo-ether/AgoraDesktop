using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
            rows.Add(DesktopSettingsPage.Empty("SettingsProviderEmpty", UiText.Get("No Providers yet"), "", ProviderIcon));
        var reorder = new ProviderReorder(_settingsPage.Viewport, () => ReducedMotion, _runtime.ReorderProviders, message => Notice(message));
        foreach (var provider in providers)
            rows.Add(BuildProviderRow(provider, reorder, providers.Count));
        rows.Add(DesktopSettingsPage.Add("SettingsAddProvider", UiText.Get("Add Provider"), OpenProviderAddPage));
        // Unlike the phone this page carries no Local Models group: the desktop has no local runner.
        body.Children.Add(DesktopSettingsPage.Group("Providers", rows.ToArray()));
    }

    private Button BuildProviderRow(DesktopProviderInfo provider, ProviderReorder reorder, int count)
    {
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        if (!provider.BuiltIn)
        {
            var badgeText = new TextBlock { Text = ProviderProtocolNames.Label(provider.Protocol),
                FontSize = 11, LineHeight = 15, LetterSpacing = .5, FontWeight = FontWeight.Medium };
            var badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), VerticalAlignment = VerticalAlignment.Center, Child = badgeText };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("PrimaryContainer"));
            badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("OnPrimaryContainer"));
            trailing.Children.Add(badge);
        }
        // Reserve the same 24 dp slot as Compose while keeping a 40 dp desktop hit area.
        var handle = MaterialControls.IconButton("ProviderHandle" + SafeName(provider.Name),
            UiText.Get("Provider options"), SettingsControls.Glyph(RoundedIcons.DragHandle), 40);
        handle.Margin = new Thickness(-8, 0);
        trailing.Children.Add(handle);

        var status = _runtime.ProviderStatus(provider);
        var row = DesktopSettingsPage.Row("SettingsProvider" + SafeName(provider.Name), provider.Name, UiText.ProviderSummary(status),
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () => OpenProviderEditor(provider), trailing, compactLabels: false);
        reorder.Attach(provider.Name, row, handle, index => OpenProviderMenu(provider, index, count, handle));
        if (!status.Configured)
        {
            var icon = (WebIcon)((Grid)row.Content!).Children[0];
            icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("EmptyIconInk"));
        }
        row.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsRightButtonPressed) { OpenProviderMenu(provider, reorder.IndexOf(row), count, row); e.Handled = true; }
        }, RoutingStrategies.Bubble);
        return row;
    }

    private void OpenProviderMenu(DesktopProviderInfo provider, int index, int count, Control anchor)
    {
        if (_moreMenu is not null || _pageDialog is not null) return;
        var entries = new List<WebMenuItem>
        {
            new("ProviderEdit", UiText.Get("Edit"), RoundedIcons.Edit, () => OpenProviderEditor(provider)),
            new("ProviderMoveUp", UiText.Get("Move up"), ProviderMoveUpIcon, () => MoveProvider(provider, -1), index > 0),
            new("ProviderMoveDown", UiText.Get("Move down"), ProviderMoveDownIcon, () => MoveProvider(provider, 1), index < count - 1)
        };
        if (provider.BuiltIn)
            entries.Add(new("ProviderRemove", UiText.Get("Remove"), DeleteGeometry, () => _ = DeleteProviderAsync(provider), Destructive: true));
        else
            entries.Add(new("ProviderDelete", UiText.Get("Delete"), DeleteGeometry, () => _ = DeleteProviderAsync(provider), Destructive: true));
        OpenMessageMenu(anchor, entries);
    }

    private void MoveProvider(DesktopProviderInfo provider, int delta)
    {
        var names = _runtime.ReadProviders().Select(entry => entry.Name).ToList();
        int index = names.FindIndex(name => string.Equals(name, provider.Name, StringComparison.Ordinal));
        int target = index + delta;
        if (index < 0 || target < 0 || target >= names.Count || index == target) return;
        names.RemoveAt(index);
        names.Insert(target, provider.Name);
        _runtime.ReorderProviders(names);
        RenderProvidersSettings();
    }

    // ---------------------------------------------------------------- add-provider picker (full page, ProviderAddPage.kt)

    private void OpenProviderAddPage()
    {
        if (_settingsNavigation is null || _pageDialog is not null) return;
        var page = new DesktopSettingsPage(UiText.Get("Add Provider"), () => NavigateSettings("provider"), () => ReducedMotion) { ScrollKey = "provider-add" };
        var existing = _runtime.ReadProviders().Select(provider => provider.Name).ToHashSet(StringComparer.Ordinal);
        string query = "";
        TextBox? searchInput = null;
        void Rebuild()
        {
            page.Body.Children.Clear();
            var searchCard = new MaterialSearchField("SettingsAddSearch", query, UiText.Get("Search Providers"));
            var input = searchCard.Input;
            searchInput = input;
            input.TextChanged += (_, _) =>
            {
                string text = input.Text ?? "";
                if (string.Equals(text, query, StringComparison.Ordinal)) return;
                query = text;
                Rebuild();
                FocusEnd(searchInput);
            };
            page.Body.Children.Add(searchCard);
            page.Body.Children.Add(DesktopSettingsPage.Group("Custom Providers",
                DesktopSettingsPage.Row("SettingsAddCustomProvider", UiText.Get("Custom Provider"),
                    UiText.Get("OpenAI, Anthropic or Google compatible endpoint"), SettingsControls.AddIcon,
                    () => OpenProviderEditor(), compactLabels: false)));
            var builtInRows = new List<Control>();
            foreach (var option in _runtime.ReadBuiltInProviderOptions())
            {
                if (query.Length > 0 && !option.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                bool added = existing.Contains(option.Name);
                var summary = added
                    ? UiText.Get("Added")
                    : _runtime.GetAccount(option.Name) is { } account
                        ? account.State.SignedIn ? account.State.Account ?? UiText.Get("Signed in") : UiText.Get("Not signed in")
                        : _runtime.GetProvider(option.Name) is { } listed
                            ? UiText.ProviderSummary(_runtime.ProviderStatus(listed))
                            : UiText.Get("Not configured");
                var row = DesktopSettingsPage.Row("SettingsAddBuiltIn" + SafeName(option.Name), option.Name, summary, ProviderIcons.For(option.Name),
                    () => OpenProviderEditor(builtIn: option), compactLabels: false);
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
                var heading = new TextBlock { Text = UiText.Get("No matching Providers"), FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium };
                heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("Muted"));
                var noMatch = new MaterialButton { Name = "SettingsAddNoMatch", Content = heading, Padding = new Thickness(16, 12, 16, 12),
                    MinHeight = 64, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Focusable = false };
                noMatch.Bind(Button.BackgroundProperty, noMatch.GetResourceObservable("Tonal1"));
                builtInRows.Add(noMatch);
            }
            page.Body.Children.Add(DesktopSettingsPage.Group("Built-in Providers", builtInRows.ToArray()));
        }
        Rebuild();
        _settingsDestination = "provider-add";
        _settingsPage = page;
        _settingsNavigation.Navigate(page);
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
    private readonly Dictionary<string, bool> _accountSignedIn = new(StringComparer.Ordinal);

    private void InitializeAccountSubscription()
    {
        foreach (string name in new[] { ChatGptAccount.ProviderDisplayName, DeepSeekAccount.ProviderDisplayName, OpenCodeAccount.ProviderDisplayName })
            _accountSignedIn[name] = _runtime.GetAccount(name)?.SignedIn == true;
        _runtime.AccountStateChanged += OnAccountStateChanged;
    }

    private void OnAccountStateChanged(string providerName, OAuthAccountState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_windowClosed) return;
            bool wasSignedIn = _accountSignedIn.GetValueOrDefault(providerName);
            _accountSignedIn[providerName] = state.SignedIn;
            if (_providerEditor is { } editor && string.Equals(editor.ProviderName, providerName, StringComparison.Ordinal))
                editor.UpdateAccountState(state);
            if (_settingsDestination == "provider")
                RenderProvidersSettings();
            RefreshProviderControls();
            if (!wasSignedIn && state.SignedIn)
                _ = SyncAccountModelsAsync(providerName);
        });
    }

    private async Task SyncAccountModelsAsync(string providerName)
    {
        try
        {
            await _runtime.SyncProviderModelsAsync(providerName, _modelSyncStop.Token);
            if (!_windowClosed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_windowClosed) return;
                    if (_settingsDestination == "models") RenderModelsSettings();
                    RefreshProviderControls();
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private void OpenProviderEditor(DesktopProviderInfo? source = null, DesktopProviderOption? builtIn = null)
    {
        if (_settingsNavigation is null || _pageDialog is not null) return;
        string targetName = source?.Name ?? builtIn?.Name ?? "";
        var account = (source?.IsAccountProvider == true || (source is null && DesktopProviderCatalog.IsAccountProvider(builtIn?.Name)))
            ? _runtime.GetAccount(targetName) : null;
        IReadOnlyList<DesktopProviderKeyEntry> storedKeys = [];
        string? activeKeyId = null;
        if (source is not null && account is null)
        {
            try { (storedKeys, activeKeyId) = _runtime.ReadProviderKeyState(source.Name); }
            catch (System.ComponentModel.Win32Exception) { Notice(UiText.Get("Could not open the credential store.")); return; }
        }
        // Keep the picker and its search/scroll state only for the pending add route.
        var picker = _settingsDestination == "provider-add" ? _settingsPage : null;
        _providerEditor?.Detach();
        var editor = new DesktopProviderEditor(source, builtIn, ReducedMotion,
            () => _ = LeaveProviderEditorAsync(picker),
            draft => SaveProviderDraft(source, draft),
            (anchor, actions) => OpenMessageMenu(anchor, actions),
            (dialog, focus) => OpenPageDialogAsync(dialog, focus),
            storedKeys, activeKeyId,
            account,
            account is null ? null : () => _runtime.StartAccountSignIn(targetName),
            account is null ? null : () => _runtime.StartAccountSignOut(targetName),
            account is null ? null : () => _runtime.CancelAccountAction(targetName));
        _providerEditor = editor;
        _settingsDestination = "provider-editor";
        _settingsPage = editor.Page;
        AddDocumentation(editor.Page, "provider");
        _settingsNavigation.Navigate(editor.Page);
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
            return failure is InvalidOperationException or ArgumentException ? UiText.Get(failure.Message) : UiText.Detail(UiText.Get("Could not save"), failure.GetType().Name);
        }
    }

    private async Task LeaveProviderEditorAsync(DesktopSettingsPage? picker)
    {
        var editor = _providerEditor;
        if (editor is null || _pageDialog is not null || _moreMenu is not null) return;
        if (editor.IsDirty)
        {
            var dialog = new WebPageDialog(UiText.Get("Discard Changes?"), ReducedMotion);
            dialog.Section.Children.Add(new TextBlock { Text = UiText.Get("Your changes have not been saved."), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
            var cancel = MaterialControls.DialogAction("Cancel", "CancelProviderDiscard"); var discard = MaterialControls.DialogAction("Discard", "ConfirmProviderDiscard");
            discard.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss(); discard.Click += (_, _) => dialog.Dismiss("discard");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(discard); dialog.Section.Children.Add(dialog.Footer);
            if (await OpenPageDialogAsync(dialog, cancel) != "discard") return;
        }
        if (_providerEditor != editor || _settingsPage != editor.Page || _settingsNavigation is null) return;
        editor.Detach();
        _providerEditor = null;
        if (picker is null || (editor.ProviderName.Length > 0 && _runtime.GetProvider(editor.ProviderName) is not null))
        {
            NavigateSettings("provider");
            return;
        }
        _settingsDestination = "provider-add";
        _settingsPage = picker;
        _settingsNavigation.Navigate(picker, RestoreSettingsFocus);
    }

    private async Task DeleteProviderAsync(DesktopProviderInfo provider)
    {
        if (_pageDialog is not null) return;
        bool builtIn = provider.BuiltIn;
        var dialog = new WebPageDialog(builtIn ? UiText.Get("Remove Provider?") : UiText.Get("Delete Provider?"), ReducedMotion);
        string warning = provider.IsAccountProvider
            ? UiText.Format("Remove '%1$s'? Its models stop working until you add it again. This cannot be undone.", provider.Name)
            : UiText.Format("Remove '%1$s'? Its stored API key is deleted and its models stop working. This cannot be undone.", provider.Name);
        var text = new TextBlock { Text = warning,
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var cancel = MaterialControls.DialogAction("Cancel", "CancelProviderDelete");
        var confirm = MaterialControls.DialogAction(builtIn ? "Remove" : "Delete", "ConfirmProviderDelete");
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

    private readonly System.Threading.CancellationTokenSource _modelSyncStop = new();
    private bool _syncingModels;
    private string _modelSearchQuery = "";
    private TextBox? _modelSearchInput;
    // Expansion state of the provider group headers, keyed "manual:<provider>" / "auto:<provider>".
    private readonly Dictionary<string, bool> _modelGroupExpanded = new(StringComparer.Ordinal);

    private Control DefaultModelsGroup()
    {
        var enabled = _runtime.ReadEnabledModels();
        var names = _runtime.ReadModelNames();
        var (activeProvider, activeModel) = ReadActiveSelection();

        var defaultRows = new List<Control>();
        if (enabled.Count == 0)
            defaultRows.Add(DesktopSettingsPage.Empty("SettingsModelsEmpty", UiText.Get("No models enabled"), "", ModelIcon, minHeight: 66));
        else
        {
            var chosen = enabled.FirstOrDefault(reference => string.Equals(reference.Provider, activeProvider, StringComparison.Ordinal)
                && string.Equals(reference.Model, activeModel, StringComparison.Ordinal));
            defaultRows.Add(DesktopSettingsPage.Row("SettingsModelDefault",
                chosen is null ? UiText.Get("Select Default Model") : names.Alias(chosen),
                chosen?.Provider ?? "", chosen is null ? ModelIcon : ProviderIcons.For(chosen.Provider),
                () => _ = OpenDefaultModelPickerAsync()));
        }
        return DesktopSettingsPage.Group("Default Model", defaultRows.ToArray());
    }

    private void RenderModelsSettings()
    {
        if (_settingsPage is null || _settingsDestination != "models") return;
        var body = _settingsPage.Body;
        var previous = body.GetVisualDescendants().OfType<MaterialSyncButton>().FirstOrDefault()?.Progress;
        body.Children.Clear();
        var providers = _runtime.ReadProviders();
        var enabled = _runtime.ReadEnabledModels();
        var enabledKeys = enabled.Select(reference => reference.Prefixed).ToHashSet(StringComparer.Ordinal);
        var fetched = _runtime.ReadFetchedModels();
        var names = _runtime.ReadModelNames();
        body.Children.Add(DefaultModelsGroup());

        var customRows = new List<Control>();
        var customGroups = providers.Where(provider => provider.Models.Count > 0).ToList();
        foreach (var provider in customGroups)
        {
            string key = "manual:" + provider.Name;
            AddModelGroup(customRows, key, provider, provider.Models.Order(StringComparer.OrdinalIgnoreCase).ToArray(), enabledKeys, false, names, "Custom");
        }
        if (customGroups.Count == 0)
            customRows.Insert(0, DesktopSettingsPage.Empty("SettingsModelsManualEmpty", UiText.Get("No custom models added"), "", ModelIcon));
        customRows.Add(DesktopSettingsPage.Add("SettingsAddCustomModel", UiText.Get("Add Custom Model"), () => _ = OpenCustomModelDialogAsync()));
        body.Children.Add(DesktopSettingsPage.Group("Custom Models", customRows.ToArray()));

        var sync = new MaterialSyncButton("SettingsModelsSync", UiText.Get("Sync from All Providers"), UiText.Get("Syncing..."),
            UiText.Get("Fetch the latest model list for all configured APIs"), "ModelSyncSpinner", _syncingModels, ReducedMotion, previous);
        sync.Click += (_, _) => _ = SyncAllModelsAsync(sync);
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
                searchActive ? UiText.Get("No matching models") : UiText.Get("No fetched models"), "", SearchIcon));
        body.Children.Add(DesktopSettingsPage.Group("Fetched Models", fetchedRows.ToArray()));
    }

    private async Task SyncAllModelsAsync(MaterialSyncButton button)
    {
        if (_syncingModels || _pageDialog is not null) return;
        var targets = _runtime.ReadProviders().Where(p => _runtime.ProviderStatus(p).Configured).Select(p => p.Name).ToList();
        if (targets.Count == 0) { Notice(UiText.Get("Configure a provider before syncing.")); return; }
        _syncingModels = true;
        button.SetSyncing(true);
        var synced = 0;
        var failures = new List<string>();
        try
        {
            foreach (var name in targets)
            {
                if (_windowClosed) return;
                try
                {
                    var outcome = await _runtime.SyncProviderModelsAsync(name, _modelSyncStop.Token);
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
        Notice(failures.Count == 0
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
        }, ReducedMotion);
        rows.Add(group);
        Update(false);

        void Update(bool animate)
        {
            arrow.Data = StreamGeometry.Parse(expanded ? ChevronUpIcon : ChevronDownIcon);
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
            if (namePrefix == "Custom") _ = OpenCustomModelDialogAsync(reference);
            else _ = OpenRenameModelDialogAsync(provider, model); };
        var check = new MaterialCheckBox(compact: false, reduced: ReducedMotion) { Classes = { "modelCheck" }, Width = 48, Height = 48, IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(check, UiText.Format(on ? "Disable %1$s" : "Enable %1$s", provider.Name + " " + model));
        check.IsCheckedChanged += (_, _) =>
        {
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
        // Keep the input target, focus, ripple and check animation mounted.
        if (_settingsPage is { } page && _settingsDestination == "models" && page.Body.Children.Count > 0)
            page.Body.Children[0] = DefaultModelsGroup();
    }

    private async Task OpenDefaultModelPickerAsync()
    {
        if (_pageDialog is not null) return;
        var enabled = _runtime.ReadEnabledModels();
        if (enabled.Count == 0) return;
        var (activeProvider, activeModel) = ReadActiveSelection();
        var names = _runtime.ReadModelNames();
        var dialog = new WebPageDialog(UiText.Get("Select Default Model"), ReducedMotion);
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
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, ClientSize.Height - 240),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var close = MaterialControls.DialogAction("Close", "CloseDefaultModel"); close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)) == "picked"
            && picked is { } choice && _runtime.GetProvider(choice.Provider) is { } provider)
        {
            ApplyProviderModel(provider, choice.Model);
            RenderModelsSettings();
        }
    }

    private async Task RemoveModelAsync(DesktopModelReference original, string label)
    {
        if (_pageDialog is not null) return;
        var dialog = new WebPageDialog(UiText.Get("Delete Custom Model?"), ReducedMotion);
        var text = new TextBlock { Text = UiText.Get("Remove %1$s from custom models?").Replace("%1$s", label),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var cancel = MaterialControls.DialogAction("Cancel", "CancelModelRemove");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmModelRemove");
        confirm.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            try
            {
                _runtime.SaveCustomModel(original, null);
                if (_newChatModel == original.Prefixed) _newChatModel = null;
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
            var reference = new DesktopModelReference(provider.Name, model);
            _runtime.SelectProviderModel(reference);
            RefreshProviderControls();
            Notice(UiText.Format("Using %1$s", _runtime.ReadModelNames().Label(reference)));
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not use this model"), error.Message)); }
    }

    private void RestoreActiveProvider()
    {
        try { _runtime.RefreshProviderBindings(); }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not restore the model"), error.GetType().Name)); }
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
        error.Text = failure is InvalidOperationException or ArgumentException ? UiText.Get(failure.Message) : UiText.Detail(UiText.Get("Could not save"), failure.GetType().Name);
        error.IsVisible = true;
    }
}
