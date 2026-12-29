using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Providers;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// Display labels in ProviderProtocol enum order. The protocol IDs are stored separately.
internal static class ProviderProtocolNames
{
    public static readonly string[] Labels = ["OpenAI", "OpenAI Responses", "Anthropic", "Gemini", "Ollama"];
    public static string Label(ProviderProtocol protocol) =>
        (int)protocol >= 0 && (int)protocol < Labels.Length ? Labels[(int)protocol] : Labels[0];
}

/// <summary>One API key of the editor draft. Save is the single commit point; dialogs only edit this list.</summary>
internal sealed record DesktopProviderKeyDraft(string Id, string Name, string Key);

/// <summary>The provider editor draft; Save publishes it, nothing before that touches the catalog.</summary>
internal sealed record DesktopProviderDraft(string Name, ProviderProtocol Protocol, string BaseUrl, bool BuiltIn,
    IReadOnlyList<DesktopProviderKeyDraft> Keys, string? ActiveKeyId);

// Full-page editor for one provider, mirroring Android's ProviderRemoteEditor: a General group with
// the custom name, a Connection group with base URL and wire format, and an API Keys group. Every
// field is an in-memory draft and Save is the single commit point. The model list is managed on the
// Models page, like the phone.
internal sealed class DesktopProviderEditor
{
    public DesktopSettingsPage Page { get; }
    public string ProviderName => providerName;
    private const string DeleteIcon = RoundedIcons.Delete;
    private const string SaveIcon = RoundedIcons.Save;
    private const string EditIcon = RoundedIcons.Edit;
    private const string LabelIcon = RoundedIcons.Label;
    private const string LinkIcon = RoundedIcons.Link;
    private const string DataObjectIcon = RoundedIcons.DataObject;
    private const string KeyIcon = RoundedIcons.Key;
    private const string SecretEyeIcon = RoundedIcons.Visibility;
    private const string SecretEyeOffIcon = RoundedIcons.VisibilityOff;

    private readonly Func<DesktopProviderDraft, string?> save;
    private readonly ISettingsSurface surface;
    private readonly ProviderModelSync sync;
    private readonly bool reduced;
    private readonly bool creating;
    private readonly bool builtIn;
    private readonly string providerName;
    private readonly string initialName;
    private readonly ProviderProtocol initialProtocol;
    private readonly string initialBaseUrl;
    private readonly string initialKeys;
    private string name;
    private string baseUrl;
    private ProviderProtocol protocol;
    private readonly List<DesktopProviderKeyDraft> keys;
    private string? activeKeyId;
    private readonly ContentControl? keysHost;
    private readonly TextBlock? error;
    private readonly IProviderAccountStatus? account;
    private readonly StackPanel? accountHost;
    private OAuthAccountState? accountState;
    private bool detailsRefreshing;
    private bool detached;
    private TextBlock? accountTitle;
    private TextBlock? accountSupporting;
    private bool? accountSupportingError;
    private ContentControl? accountTrailing;
    private StackPanel? accountInfo;
    private readonly Dictionary<AccountDetailKind, MaterialLoadingValue> accountValues = new();

    public bool IsDirty => account is null && (
        !string.Equals(name, initialName, StringComparison.Ordinal) || protocol != initialProtocol
        || !string.Equals(baseUrl, initialBaseUrl, StringComparison.Ordinal) || KeySnapshot() != initialKeys);

    public DesktopProviderEditor(DesktopProviderInfo? source, DesktopProviderOption? builtInOption,
        ISettingsSurface surface, ProviderModelSync sync, Action back, Func<DesktopProviderDraft, string?> save,
        IReadOnlyList<DesktopProviderKeyEntry> storedKeys, string? storedActiveKeyId, IProviderAccountStatus? account)
    {
        this.save = save;
        this.surface = surface;
        this.sync = sync;
        reduced = surface.ReducedMotion;
        this.account = account;
        builtIn = source?.BuiltIn ?? builtInOption is not null;
        creating = source is null && builtInOption is null;
        providerName = source?.Name ?? builtInOption?.Name ?? "";
        name = providerName;
        protocol = source?.Protocol ?? builtInOption?.Protocol ?? ProviderProtocol.OpenAiChat;
        baseUrl = source?.BaseUrl ?? builtInOption?.BaseUrl ?? "";
        keys = [.. storedKeys.Select(key => new DesktopProviderKeyDraft(key.Id, key.Name, key.Secret))];
        activeKeyId = storedActiveKeyId ?? (keys.Count == 1 ? keys[0].Id : null);
        // The phone titles the page after the provider; a custom provider follows the draft name,
        // while the create route keeps the fixed "Custom Provider" heading.
        Page = new DesktopSettingsPage(creating ? UiText.Get("Custom Provider") : providerName, back, () => reduced);
        var body = Page.Body;

        if (account is not null)
        {
            initialName = name; initialProtocol = protocol; initialBaseUrl = baseUrl; initialKeys = "";
            accountHost = new StackPanel { Name = "ProviderEditorAccountHost", Spacing = 24 };
            body.Children.Add(accountHost);
            accountState = account.State;
            RenderAccount();
            if (accountState.SignedIn) StartRefreshDetails();
            return;
        }

        // General (custom only): the provider name, an McpLabeledField caption above an outlined field.
        if (!builtIn)
        {
            var nameBox = new MaterialTextField { Name = "ProviderEditorName", Text = name, PlaceholderText = UiText.Get("Provider Name") };
            nameBox.TextChanging += (_, _) => { name = nameBox.Text ?? ""; if (!creating) UpdateTitle(); HideError(); };
            body.Children.Add(DesktopSettingsPage.Group("General",
                DesktopSettingsPage.IconFieldRow("ProviderEditorGeneralName", LabelIcon, UiText.Get("Provider Name"), nameBox)));
        }

        bool responses = protocol == ProviderProtocol.OpenAiResponses;
        var responseRow = DesktopSettingsPage.Switch("ProviderResponses", "Responses API",
            UiText.Get("Use the provider’s /responses endpoint instead of Chat Completions."), DataObjectIcon, () => responses,
            () => { responses = !responses; protocol = responses ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat; });
        bool ShowResponses() => builtIn ? providerName == "OpenAI" :
            protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses;
        var connection = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var urlBox = new MaterialTextField { Name = "ProviderEditorBaseUrl", Text = baseUrl, FontSize = 14, FontWeight = FontWeight.Normal, Height = 56, Padding = new Thickness(15, 0),
            VerticalContentAlignment = VerticalAlignment.Center, PlaceholderText = "https://..." };
        urlBox.TextChanging += (_, _) => { baseUrl = urlBox.Text ?? ""; HideError(); };
        var connectionRows = new List<Control> { DesktopSettingsPage.IconFieldRow("ProviderEditorConnectionUrl", LinkIcon, UiText.Get("Base URL"), urlBox) };
        if (!builtIn)
        {
            // Same three selectable wire protocols as Android's CustomEndpointProtocolSelector; a stored
            // protocol outside the trio stays in the draft until the user taps a pill, matching Android's
            // indexOf(selected).coerceAtLeast(0) display.
            DesktopPillTabs? protocolTabs = null;
            protocolTabs = new DesktopPillTabs(ProtocolTabTitles, "ProviderProtocolTab", reduced,
                index =>
                {
                    protocol = index == 0 && responses ? ProviderProtocol.OpenAiResponses : ProtocolTabProtocols[index];
                    protocolTabs!.Select(index);
                    RenderConnection();
                });
            protocolTabs.Select(ProtocolTabIndex(protocol), false);
            connectionRows.Add(DesktopSettingsPage.IconFieldRow("ProviderEditorConnectionProtocol", DataObjectIcon, UiText.Get("API format"), protocolTabs));
        }
        void RenderConnection()
        {
            if (connection.Content is StackPanel old) old.Children.Clear();
            var rows = new List<Control>(connectionRows);
            if (ShowResponses()) rows.Add(responseRow);
            connection.Content = DesktopSettingsPage.Group(builtIn ? "Base URL" : "Connection", [.. rows]);
        }
        RenderConnection();
        body.Children.Add(connection);

        // API Keys: the draft key list, re-rendered whenever a dialog commits into it.
        keysHost = new ContentControl { Name = "ProviderEditorKeys", HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(keysHost);

        error = new TextBlock { Name = "ProviderEditorError", FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        error.Bind(TextBlock.ForegroundProperty, Page.GetResourceObservable("Error"));
        body.Children.Add(error);

        var accept = SettingsControls.Action(SaveIcon, UiText.Get("Save"));
        accept.Name = "ProviderEditorSave";
        accept.Click += (_, _) => Commit();
        Page.HeaderActions.Children.Add(accept);
        RenderKeys();
        initialName = name; initialProtocol = protocol; initialBaseUrl = baseUrl; initialKeys = KeySnapshot();
    }

    private void UpdateTitle()
    {
        if (creating) return;
        string display = name.Trim();
        Page.Heading.Text = display.Length > 0 ? display : providerName;
    }

    // The three selectable wire protocols, in Android's CustomEndpointProtocol.selectable order.
    private static readonly string[] ProtocolTabTitles = ["OpenAI", "Google", "Anthropic"];
    private static readonly ProviderProtocol[] ProtocolTabProtocols =
        [ProviderProtocol.OpenAiChat, ProviderProtocol.Gemini, ProviderProtocol.Anthropic];

    private static int ProtocolTabIndex(ProviderProtocol protocol)
    {
        int index = Array.IndexOf(ProtocolTabProtocols, protocol);
        return index < 0 ? 0 : index;
    }

    // ---------------------------------------------------------------- API Keys group

    private string KeyDisplayName()
    {
        string display = (creating ? name : providerName).Trim();
        return display.Length > 0 ? display : UiText.Get("Custom Provider");
    }

    // Match the mobile preview without exposing an entire short key or suggesting a missing key exists.
    internal static string MaskKey(string key) => key.Length switch
    {
        0 => "",
        <= 8 => "••••••••",
        _ => key[..4] + "••••••••" + key[^4..]
    };

    private void RenderKeys()
    {
        var rows = new List<Control>();
        if (keys.Count == 0)
        {
            var empty = DesktopSettingsPage.Empty("ProviderEditorKeysEmpty", UiText.Format("No keys configured for %1$s", KeyDisplayName()), "", KeyIcon);
            empty.MinHeight = 64;
            rows.Add(empty);
        }
        for (int index = 0; index < keys.Count; index++) rows.Add(BuildKeyRow(keys[index], index));
        rows.Add(DesktopSettingsPage.Add("ProviderEditorAddKey", UiText.Get("Add New Key"), () => _ = OpenKeyDialogAsync(null)));
        if (keysHost is not null) keysHost.Content = DesktopSettingsPage.Group("API Keys", [.. rows]);
    }

    private Button BuildKeyRow(DesktopProviderKeyDraft key, int index)
    {
        bool active = string.Equals(key.Id, activeKeyId, StringComparison.Ordinal);
        var radio = new MaterialRadioButton { Name = "ProviderKeyChoice", IsChecked = active, Width = 24, Height = 24,
            MinWidth = 24, MinHeight = 24, Padding = new Thickness(0), IsHitTestVisible = false, Focusable = false,
            VerticalAlignment = VerticalAlignment.Center };
        var labels = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock { Text = key.Name, FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium };
        heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("OnSurface"));
        var masked = new TextBlock { Text = MaskKey(key.Key), FontSize = 14, LineHeight = 18, Padding = new Thickness(0, 0, 2, 0),
            TextTrimming = TextTrimming.CharacterEllipsis };
        masked.Bind(TextBlock.ForegroundProperty, masked.GetResourceObservable("Muted"));
        labels.Children.Add(heading); labels.Children.Add(masked);
        var more = SettingsControls.More(UiText.Get("Key options"));
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Click += (_, e) => { e.Handled = true; if (!detached) surface.ShowMenu(more,
            [new("ProviderEditorKeyEdit" + index, UiText.Get("Edit"), EditIcon, () => _ = OpenKeyDialogAsync(key)),
             new("ProviderEditorKeyDelete" + index, UiText.Get("Delete"), DeleteIcon, () => _ = ConfirmDeleteKeyAsync(key), Destructive: true)]); };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        grid.Children.Add(radio);
        Grid.SetColumn(labels, 2); grid.Children.Add(labels);
        Grid.SetColumn(more, 3); grid.Children.Add(more);
        var row = new MaterialButton { Name = "ProviderEditorKey" + index, Content = grid, Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center };
        row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        AutomationProperties.SetName(row, key.Name);
        row.Click += (_, _) => { if (!active) { activeKeyId = key.Id; RenderKeys(); } };
        return row;
    }

    private async Task OpenKeyDialogAsync(DesktopProviderKeyDraft? existing)
    {
        bool isEdit = existing is not null;
        var dialog = new WebPageDialog(isEdit ? UiText.Get("Edit API Key") : UiText.Get("Add API Key"), reduced) { PreferredWidth = 560 };
        var nameBox = new MaterialTextField { Name = "ProviderKeyName", Text = existing?.Name ?? "",
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
        var keyBox = new MaterialTextField { Name = "ProviderKeySecret", Text = existing?.Key ?? "",
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, PasswordChar = '\u2022',
            VerticalContentAlignment = VerticalAlignment.Center };
        var eye = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(SecretEyeIcon) };
        var toggle = new MaterialButton { Content = eye, Width = 40, Height = 40, Classes = { "icon" },
            VerticalAlignment = VerticalAlignment.Center };
        bool visible = false;
        AutomationProperties.SetName(toggle, UiText.Get("Show API key"));
        toggle.Click += (_, _) =>
        {
            visible = !visible;
            keyBox.PasswordChar = visible ? '\0' : '\u2022';
            eye.Data = StreamGeometry.Parse(visible ? SecretEyeOffIcon : SecretEyeIcon);
            AutomationProperties.SetName(toggle, visible ? UiText.Get("Hide API key") : UiText.Get("Show API key"));
        };
        var keyGrid = new Grid { MinHeight = 56, ColumnDefinitions = new ColumnDefinitions("*,46") };
        keyBox.MinHeight = 0;
        keyGrid.Children.Add(keyBox); Grid.SetColumn(toggle, 1); keyGrid.Children.Add(toggle);
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(new WebOutlinedField(UiText.Get("Name (e.g. Workspace)"), nameBox, floating: true));
        fields.Children.Add(new WebOutlinedField(UiText.Format("%1$s API Key", KeyDisplayName()), keyGrid, floating: true));
        dialog.Section.Children.Add(fields);
        dialog.Footer.MinHeight = 48;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelProviderKey");
        var confirm = MaterialControls.DialogAction(isEdit ? "Save" : "Add", "ConfirmProviderKey");
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(keyBox.Text)) return;
            var entry = new DesktopProviderKeyDraft(existing?.Id ?? Guid.NewGuid().ToString("N"),
                (nameBox.Text ?? "").Trim(), (keyBox.Text ?? "").Trim());
            if (isEdit)
            {
                int position = keys.FindIndex(key => string.Equals(key.Id, entry.Id, StringComparison.Ordinal));
                if (position >= 0) keys[position] = entry;
            }
            else
            {
                keys.Add(entry);
                if (activeKeyId is null) activeKeyId = entry.Id;
            }
            dialog.Dismiss("saved");
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        if (!detached && await surface.ShowAsync(dialog, dialog) == "saved" && !detached) RenderKeys();
    }

    private async Task ConfirmDeleteKeyAsync(DesktopProviderKeyDraft key)
    {
        var dialog = new WebPageDialog(UiText.Get("Delete API Key?"), reduced);
        var text = new TextBlock { Text = UiText.Format("Are you sure you want to delete '%1$s'? This cannot be undone.", key.Name),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        dialog.Section.Children.Add(text);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelProviderKeyDelete");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmProviderKeyDelete");
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            keys.RemoveAll(entry => string.Equals(entry.Id, key.Id, StringComparison.Ordinal));
            if (string.Equals(key.Id, activeKeyId, StringComparison.Ordinal))
                activeKeyId = keys.Count > 0 ? keys[0].Id : null;
            dialog.Dismiss("deleted");
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        if (!detached && await surface.ShowAsync(dialog, cancel) == "deleted" && !detached) RenderKeys();
    }

    // ---------------------------------------------------------------- commit

    private void Commit()
    {
        if (detached || !surface.IsCurrent(Page)) return;
        string trimmed = name.Trim();
        if (trimmed.Length == 0) { ShowError(UiText.Get("Enter a provider name.")); return; }
        if (!builtIn && baseUrl.Trim().Length == 0) { ShowError(UiText.Get("Base URL is required.")); return; }
        string? failure = save(new DesktopProviderDraft(trimmed, protocol, baseUrl.Trim(), builtIn, [.. keys], activeKeyId));
        if (failure is not null) ShowError(failure);
    }

    private string KeySnapshot() => string.Join('\u001f',
        keys.Select(key => string.Join('\u001e', key.Id, key.Name, key.Key))) + '\u001d' + (activeKeyId ?? "");

    private void ShowError(string message) { if (error is null) return; error.Text = message; error.IsVisible = true; error.BringIntoView(); }
    private void HideError() { if (error is { IsVisible: true }) error.IsVisible = false; }

    // ---------------------------------------------------------------- account mode (ProviderAccountSettings.kt)

    public void UpdateAccountState(OAuthAccountState state)
    {
        if (detached || account is null) return;
        bool justSignedIn = !(accountState?.SignedIn ?? false) && state.SignedIn;
        accountState = state;
        RenderAccount();
        if (justSignedIn) StartRefreshDetails();
    }

    public void Detach() => detached = true;

    private void StartRefreshDetails()
    {
        if (detached || account is null || detailsRefreshing) return;
        detailsRefreshing = true;
        RenderAccount();
        _ = RefreshDetailsAsync();
    }

    private async Task RefreshDetailsAsync()
    {
        try
        {
            if (account is not null) await sync.RefreshDetailsAsync(account).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sync.Stopped) { }
        catch (Exception failure)
        {
            System.Diagnostics.Trace.TraceWarning("Account details refresh failed ({0}).", failure.GetType().Name);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (detached || sync.Stopped || account is null) return;
                detailsRefreshing = false;
                accountState = account.State;
                RenderAccount();
            });
        }
    }

    // Account rows stay mounted while the state changes so each figure can cross-fade with
    // the loading capsule; only their contents are swapped in place.
    private void RenderAccount()
    {
        if (account is null || accountHost is null) return;
        if (accountTitle is null) BuildAccount();
        var state = accountState ?? account.State;
        accountTitle!.Text = state.Busy
            ? UiText.Get("Waiting for the browser…")
            : state.SignedIn
                ? state.Account ?? UiText.Get("Signed in")
                : UiText.Get("Not signed in");
        accountSupporting!.Text = state switch
        {
            { Error: { } errorText } => UiText.Get(errorText),
            { DeviceCode: { } code } => string.Format(CultureInfo.CurrentCulture, UiText.Get("Enter code {0}"), code),
            { SignedIn: true } => UiText.Get("Signed in"),
            _ when account.ProviderName == OpenCodeAccount.ProviderDisplayName => UiText.Get("Sign in with an OpenCode Go subscription."),
            _ => UiText.Get("Sign in with your account in the browser. No API key needed.")
        };
        bool error = state.Error is not null;
        if (accountSupportingError != error)
        {
            accountSupportingError = error;
            accountSupporting.Bind(TextBlock.ForegroundProperty, accountSupporting.GetResourceObservable(error ? "Error" : "Muted"));
        }

        Control trailing;
        if (state.Busy)
        {
            var spinner = new WebCircularProgress(18, 2, reduced) { VerticalAlignment = VerticalAlignment.Center };
            spinner.Bind(WebCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
            trailing = BuildAccountActionButton("ProviderAccountCancel", UiText.Get("Cancel"), spinner, () => { if (!detached && surface.IsCurrent(Page)) sync.Accounts.CancelAccountAction(providerName); });
        }
        else if (state.SignedIn)
        {
            var icon = new WebIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.Logout), VerticalAlignment = VerticalAlignment.Center };
            trailing = BuildAccountActionButton("ProviderAccountSignOut", UiText.Get("Sign out"), icon, () => { if (!detached && surface.IsCurrent(Page)) sync.Accounts.StartAccountSignOut(providerName); });
        }
        else
        {
            var icon = new WebIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.Login), VerticalAlignment = VerticalAlignment.Center };
            trailing = BuildAccountActionButton("ProviderAccountSignIn", UiText.Get("Sign in"), icon, () => { if (!detached && surface.IsCurrent(Page)) sync.Accounts.StartAccountSignIn(providerName); });
        }
        accountTrailing!.Content = trailing;

        bool showInfo = state.SignedIn && account.DetailKinds.Count > 0;
        if (accountInfo is not null) accountInfo.IsVisible = showInfo;
        if (!showInfo) return;
        foreach (var kind in account.DetailKinds)
        {
            string? value = state.Details.FirstOrDefault(d => d.Kind == kind)?.Value;
            // ProviderAccountSettings: StatsLoadingValue(loading = detailsRefreshing && value == null).
            bool loading = value is null && detailsRefreshing;
            string displayValue = value ?? (kind != AccountDetailKind.Plan
                ? "—"
                : state.PlanAccessGranted
                    ? UiText.Get("Access granted · Tier not shared")
                    : UiText.Get("Unknown"));
            accountValues[kind].Update(displayValue, loading);
        }
    }

    private void BuildAccount()
    {
        if (account is null || accountHost is null) return;
        var leading = new WebIcon
        {
            Width = 24,
            Height = 24,
            Data = StreamGeometry.Parse(RoundedIcons.AccountCircle),
            VerticalAlignment = VerticalAlignment.Center
        };
        leading.Bind(WebIcon.ForegroundProperty, leading.GetResourceObservable("Primary"));

        accountTitle = new TextBlock
        {
            Name = "ProviderAccountTitle",
            FontSize = 16,
            LineHeight = 20,
            LetterSpacing = .5,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap
        };
        accountTitle.Bind(TextBlock.ForegroundProperty, accountTitle.GetResourceObservable("OnSurface"));

        accountSupporting = new TextBlock
        {
            Name = "ProviderAccountSupporting",
            FontSize = 13,
            LineHeight = 17,
            LetterSpacing = .25,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap
        };

        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(accountTitle);
        labels.Children.Add(accountSupporting);

        accountTrailing = new ContentControl { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        grid.Children.Add(leading);
        Grid.SetColumn(labels, 2);
        grid.Children.Add(labels);
        Grid.SetColumn(accountTrailing, 3);
        grid.Children.Add(accountTrailing);

        var accountRow = new Border
        {
            Name = "ProviderAccountRow",
            Padding = new Thickness(16),
            Child = grid
        };
        accountRow.Bind(Border.BackgroundProperty, accountRow.GetResourceObservable("Tonal1"));
        accountHost.Children.Add(DesktopSettingsPage.Group("Account", accountRow));

        if (account.DetailKinds.Count == 0) return;
        var detailRows = new List<Control>(account.DetailKinds.Count);
        foreach (var kind in account.DetailKinds)
        {
            string detailLabel = kind switch
            {
                AccountDetailKind.Plan => UiText.Get("Plan"),
                AccountDetailKind.Balance => UiText.Get("Topped-up balance"),
                AccountDetailKind.BonusBalance => UiText.Get("Granted balance"),
                _ => ""
            };
            string detailIcon = kind switch
            {
                AccountDetailKind.Plan => RoundedIcons.WorkspacePremium,
                AccountDetailKind.Balance => RoundedIcons.AccountBalanceWallet,
                AccountDetailKind.BonusBalance => RoundedIcons.CardGiftcard,
                _ => RoundedIcons.AccountCircle
            };

            var icon = new WebIcon
            {
                Width = 24,
                Height = 24,
                Data = StreamGeometry.Parse(detailIcon),
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));

            var detailLabels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var valueText = new TextBlock
            {
                Name = "ProviderAccountDetailValue" + kind,
                FontSize = 16,
                LineHeight = 20,
                LetterSpacing = .5,
                FontWeight = FontWeight.Medium,
                TextWrapping = TextWrapping.Wrap
            };
            valueText.Bind(TextBlock.ForegroundProperty, valueText.GetResourceObservable("OnSurface"));
            var value = new MaterialLoadingValue(valueText, 88, 20, loading: false, reduced, "ProviderAccountDetailPlaceholder" + kind);
            accountValues[kind] = value;
            var labelText = new TextBlock
            {
                Text = detailLabel,
                FontSize = 13,
                LineHeight = 17,
                LetterSpacing = .25,
                FontWeight = FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap
            };
            labelText.Bind(TextBlock.ForegroundProperty, labelText.GetResourceObservable("Muted"));
            detailLabels.Children.Add(value);
            detailLabels.Children.Add(labelText);

            var detailGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*") };
            detailGrid.Children.Add(icon);
            Grid.SetColumn(detailLabels, 2);
            detailGrid.Children.Add(detailLabels);

            var row = new Border
            {
                Name = "ProviderAccountDetail" + kind,
                Padding = new Thickness(16),
                Child = detailGrid
            };
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
            detailRows.Add(row);
        }
        accountInfo = DesktopSettingsPage.Group("Account info", [.. detailRows]);
        accountInfo.IsVisible = false;
        accountHost.Children.Add(accountInfo);
    }

    private Button BuildAccountActionButton(string name, string label, Control leading, Action click)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(leading);
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 14,
            LineHeight = 20,
            LetterSpacing = .1,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });
        var button = new MaterialButton
        {
            Name = name,
            Classes = { "textAction" },
            CornerRadius = new CornerRadius(20),
            VerticalAlignment = VerticalAlignment.Center,
            Content = content
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            if (!button.IsLoaded || accountTrailing?.Content != button || account == null ||
                !ReferenceEquals(sync.Accounts.GetAccount(providerName), account) || !ReferenceEquals(accountState, account.State)) return;
            click();
        };
        return button;
    }
}
