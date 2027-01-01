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

internal interface IProviderEditor
{
    DesktopSettingsPage Page { get; }
    string ProviderName { get; }
    bool IsDirty { get; }
    void Detach();
}

internal sealed class ProviderCatalogSettings(IProviderCatalogEditor catalog, ProviderModelSync sync,
    IProviderSettingsHost host, string deleteIcon)
{
    private IProviderEditor? _providerEditor;
    private DesktopSettingsPage? _page;
    private DesktopSettingsPage? _picker;
    private long listing, opening;

    public void Open(DesktopSettingsPage page)
    {
        _page = page;
        RenderProvidersSettings();
    }

    public void Detach()
    {
        ++listing;
        ++opening;
        _providerEditor?.Detach();
        _providerEditor = null;
        _page = _picker = null;
    }

    public void AccountChanged(string name, OAuthAccountState state, bool signedIn)
    {
        if (_providerEditor is ProviderAccountEditor editor && editor.ProviderName == name)
            editor.UpdateAccountState(state, signedIn);
        if (_providerEditor == null && _picker == null) RenderProvidersSettings();
        host.ModelsChanged();
    }

    private const string ProviderMoveUpIcon = RoundedIcons.ArrowUpward;
    private const string ProviderMoveDownIcon = RoundedIcons.ArrowDownward;

    // ---------------------------------------------------------------- providers page

    private void RenderProvidersSettings()
    {
        if (_page is not { } page || !host.IsCurrent(page)) return;
        var body = page.Body;
        body.Children.Clear();
        var providers = catalog.ReadProviders();
        var rows = new List<Control>();
        if (providers.Count == 0)
            rows.Add(DesktopSettingsPage.Empty("SettingsProviderEmpty", UiText.Get("No Providers yet"), "", RoundedIcons.Api));
        var reorder = new ProviderReorder(page.Viewport, () => host.ReducedMotion, order =>
        {
            if (host.IsCurrent(page)) catalog.ReorderProviders(order);
        }, host.Notice);
        foreach (var provider in providers)
            rows.Add(BuildProviderRow(page, provider, reorder, providers.Count));
        rows.Add(DesktopSettingsPage.Add("SettingsAddProvider", UiText.Get("Add Provider"), () => OpenProviderAddPage(page)));
        // Unlike the phone this page carries no Local Models group: the desktop has no local runner.
        body.Children.Add(DesktopSettingsPage.Group("Providers", rows.ToArray()));
        _ = ShowAvailabilityAsync(page, ++listing, providers, rows);
    }

    private async Task ShowAvailabilityAsync(DesktopSettingsPage page, long version,
        IReadOnlyList<DesktopProviderInfo> providers, List<Control> rows)
    {
        bool Current() => version == listing && host.IsCurrent(page) && !sync.Stopped;
        // One prompt at a time. Keep rows usable while the system keyring is locked.
        for (int index = 0; index < providers.Count && Current(); ++index)
        {
            var provider = providers[index];
            ProviderAvailability status;
            try { status = await sync.ReadAsync(() => catalog.ProviderStatus(provider)); }
            catch (Exception)
            {
                if (!Current()) return;
                status = new(ProviderState.CredentialsUnavailable);
            }
            if (!Current()) return;
            var grid = (Grid)((Button)rows[index]).Content!;
            var labels = (StackPanel)grid.Children[1];
            ((TextBlock)labels.Children[1]).Text = UiText.ProviderSummary(status);
            var icon = (MaterialIcon)grid.Children[0];
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(status.Configured ? "Primary" : "EmptyIconInk"));
        }
    }

    private Button BuildProviderRow(DesktopSettingsPage page, DesktopProviderInfo provider, ProviderReorder reorder, int count)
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

        var row = DesktopSettingsPage.Row("SettingsProvider" + SafeName(provider.Name), UiText.ProviderLabel(provider.Name, provider.BuiltIn), UiText.Get("Loading…"),
            provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api, () => OpenProviderEditor(page, provider), trailing,
            compactLabels: false, iconColor: "EmptyIconInk");
        reorder.Attach(provider.Name, row, handle, index => OpenProviderMenu(page, provider, index, count, handle));
        row.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsRightButtonPressed) { OpenProviderMenu(page, provider, reorder.IndexOf(row), count, row); e.Handled = true; }
        }, RoutingStrategies.Bubble);
        return row;
    }

    private void OpenProviderMenu(DesktopSettingsPage page, DesktopProviderInfo provider, int index, int count, Control anchor)
    {
        if (!anchor.IsLoaded || host.MenuOpen || host.DialogOpen) return;
        var entries = new List<MaterialMenuItem>
        {
            new("ProviderEdit", UiText.Get("Edit"), RoundedIcons.Edit, () => OpenProviderEditor(page, provider)),
            new("ProviderMoveUp", UiText.Get("Move up"), ProviderMoveUpIcon, () => MoveProvider(provider, -1), index > 0),
            new("ProviderMoveDown", UiText.Get("Move down"), ProviderMoveDownIcon, () => MoveProvider(provider, 1), index < count - 1)
        };
        if (provider.BuiltIn)
            entries.Add(new("ProviderRemove", UiText.Get("Remove"), deleteIcon, () => _ = DeleteProviderAsync(provider), Destructive: true));
        else
            entries.Add(new("ProviderDelete", UiText.Get("Delete"), deleteIcon, () => _ = DeleteProviderAsync(provider), Destructive: true));
        host.ShowMenu(anchor, entries);
    }

    private void MoveProvider(DesktopProviderInfo provider, int delta)
    {
        if (_page == null || !host.IsCurrent(_page) || _picker != null || _providerEditor != null) return;
        var names = catalog.ReadProviders().Select(entry => entry.Name).ToList();
        int index = names.FindIndex(name => string.Equals(name, provider.Name, StringComparison.Ordinal));
        int target = index + delta;
        if (index < 0 || target < 0 || target >= names.Count || index == target) return;
        names.RemoveAt(index);
        names.Insert(target, provider.Name);
        catalog.ReorderProviders(names);
        RenderProvidersSettings();
    }

    // ---------------------------------------------------------------- add-provider picker (full page, ProviderAddPage.kt)

    private void OpenProviderAddPage(DesktopSettingsPage from)
    {
        if (_page is not { } origin || !host.IsCurrent(origin) || host.DialogOpen) return;
        if (from != origin) return;
        var page = new DesktopSettingsPage(UiText.Get("Add Provider"), () => host.ReturnToProviders(), () => host.ReducedMotion) { ScrollKey = "provider-add" };
        string query = "";
        TextBox? searchInput = null;
        void Rebuild()
        {
            var existing = catalog.ReadProviders().Select(provider => provider.Name).ToHashSet(StringComparer.Ordinal);
            page.Body.Children.Clear();
            var searchCard = new MaterialSearchField("SettingsAddSearch", query, UiText.Get("Search Providers"));
            var input = searchCard.Input;
            searchInput = input;
            input.TextChanged += (_, _) =>
            {
                if (_page != page || input != searchInput || !host.IsCurrent(page)) return;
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
                    () => OpenProviderEditor(page), compactLabels: false)));
            var builtInRows = new List<Control>();
            foreach (var option in catalog.ReadBuiltInProviderOptions())
            {
                var label = UiText.ProviderLabel(option.Name);
                if (query.Length > 0 && !option.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !label.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                bool added = existing.Contains(option.Name);
                var summary = added
                    ? UiText.Get("Added")
                    : sync.Accounts.GetAccount(option.Name) is { } account
                        ? account.State.SignedIn ? account.State.Account ?? UiText.Get("Signed in") : UiText.Get("Not signed in")
                        : UiText.Get("Not configured");
                var row = DesktopSettingsPage.Row("SettingsAddBuiltIn" + SafeName(option.Name), label, summary, ProviderIcons.For(option.Name),
                    () => OpenProviderEditor(page, builtIn: option), compactLabels: false);
                if (added)
                {
                    row.IsHitTestVisible = false; row.Focusable = false;
                    var grid = (Grid)row.Content!;
                    var icon = (MaterialIcon)grid.Children[0];
                    icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("EmptyIconInk"));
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
        _page = _picker = page;
        host.ShowProviderPage(page, false);
    }

    private async void OpenProviderEditor(DesktopSettingsPage from, DesktopProviderInfo? source = null, DesktopProviderOption? builtIn = null)
    {
        if (_page is not { } origin || !host.IsCurrent(origin) || host.DialogOpen) return;
        if (from != origin || _providerEditor != null) return;
        long request = ++opening;
        bool Current() => request == opening && _page == origin && host.IsCurrent(origin) && !host.DialogOpen && !host.MenuOpen;
        string targetName = source?.Name ?? builtIn?.Name ?? "";
        var account = (source?.IsAccountProvider == true || (source is null && DesktopProviderCatalog.IsAccountProvider(builtIn?.Name)))
            ? sync.Accounts.GetAccount(targetName) : null;
        var picker = _picker;
        void Back() => LeaveProviderEditor(picker);
        IProviderEditor editor;
        if (account != null)
        {
            var current = catalog.GetProvider(targetName);
            if (source == null ? current != null : current?.IsAccountProvider != true) return;
            editor = new ProviderAccountEditor(account, host, sync, Back);
        }
        else
        {
            IProviderConnectionEdit? connection;
            try { connection = await sync.ReadAsync(() => catalog.BeginConnectionEdit(source, builtIn)); }
            catch (Exception)
            {
                if (Current()) host.Notice(UiText.Get("Could not open the credential store."));
                return;
            }
            if (!Current()) { connection?.Dispose(); return; }
            if (connection == null)
            {
                host.Notice(UiText.Get("Failed to submit. Please try again."));
                if (_picker == null) RenderProvidersSettings();
                return;
            }
            editor = new DesktopProviderEditor(source, builtIn, host, sync, Back,
                () => { host.ModelsChanged(); host.ReturnToProviders(); }, connection);
            editor.Page.Draft = new(editor.Page, host, "Provider", () => editor.IsDirty);
        }
        _providerEditor = editor;
        _page = editor.Page;
        host.ShowProviderPage(editor.Page, true);
    }

    private void LeaveProviderEditor(DesktopSettingsPage? picker)
    {
        var editor = _providerEditor;
        if (editor is null || !host.IsCurrent(editor.Page) || host.DialogOpen || host.MenuOpen) return;
        editor.Detach();
        _providerEditor = null;
        if (picker is null || (editor.ProviderName.Length > 0 && catalog.GetProvider(editor.ProviderName) is not null))
        {
            host.ReturnToProviders();
            return;
        }
        _page = picker;
        host.ShowProviderPage(picker, false, restoreFocus: true);
    }

    private async Task DeleteProviderAsync(DesktopProviderInfo provider)
    {
        if (_page is not { } page || !host.IsCurrent(page) || host.DialogOpen) return;
        var deletion = catalog.PrepareDeletion(provider);
        bool builtIn = provider.BuiltIn;
        var dialog = new MaterialPageDialog(builtIn ? UiText.Get("Remove Provider?") : UiText.Get("Delete Provider?"), host.ReducedMotion);
        string warning = provider.IsAccountProvider
            ? UiText.Format("Remove '%1$s'? Its models stop working until you add it again. This cannot be undone.", UiText.ProviderLabel(provider.Name, provider.BuiltIn))
            : UiText.Format("Remove '%1$s'? Its stored API key is deleted and its models stop working. This cannot be undone.", provider.Name);
        var text = new TextBlock { Text = warning,
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var confirm = MaterialControls.DialogAction(builtIn ? "Remove" : "Delete", "ConfirmProviderDelete");
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        confirm.Click += async (_, _) =>
        {
            if (!confirm.IsEnabled || !confirm.IsLoaded || !dialog.Section.IsHitTestVisible || !host.IsCurrent(page)) return;
            confirm.IsEnabled = false;
            try
            {
                bool deleted = false;
                await host.Writes.RunAsync(async () => { deleted = await Task.Run(deletion.TryCommitAsync); });
                if (!host.IsCurrent(page)) return;
                if (!deleted) { text.Text = UiText.Get("Failed to submit. Please try again."); return; }
                host.ModelsChanged();
                dialog.Dismiss("deleted");
            }
            catch (Exception failure)
            {
                if (!host.IsCurrent(page)) return;
                text.Text = failure.Message;
                confirm.IsEnabled = true;
            }
        };
        dialog.Section.Children.Add(text);
        var cancel = dialog.AddActions("CancelProviderDelete", confirm);
        if (await host.ShowAsync(dialog, cancel) == "deleted" && host.IsCurrent(page)) RenderProvidersSettings();
    }
}
