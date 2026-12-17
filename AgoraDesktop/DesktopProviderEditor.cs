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

namespace AgoraDesktop;

// Wire labels for the ProviderProtocol enum, in enum order: OpenAiChat, OpenAiResponses, Anthropic, Gemini, Ollama.
internal static class ProviderProtocolNames
{
    public static readonly string[] Labels = ["OpenAI", "OpenAI Responses", "Anthropic Messages", "Gemini", "Ollama"];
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
    private readonly Action<Button, WebMenuItem[]> menu;
    private readonly Func<WebPageDialog, Control?, Task<string?>> openDialog;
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
    private readonly ContentControl keysHost;
    private readonly TextBlock error;

    public bool IsDirty => !string.Equals(name, initialName, StringComparison.Ordinal) || protocol != initialProtocol
        || !string.Equals(baseUrl, initialBaseUrl, StringComparison.Ordinal) || KeySnapshot() != initialKeys;

    public DesktopProviderEditor(DesktopProviderInfo? source, DesktopProviderOption? builtInOption, bool reduced,
        Action back, Func<DesktopProviderDraft, string?> save, Action<Button, WebMenuItem[]> menu,
        Func<WebPageDialog, Control?, Task<string?>> openDialog,
        IReadOnlyList<DesktopProviderKeyEntry> storedKeys, string? storedActiveKeyId)
    {
        this.save = save; this.menu = menu; this.openDialog = openDialog; this.reduced = reduced;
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
        Page = new DesktopSettingsPage(creating ? "Custom Provider" : providerName, back, () => reduced);
        var body = Page.Body;

        // General (custom only): the provider name, an McpLabeledField caption above an outlined field.
        if (!builtIn)
        {
            var nameBox = new TextBox { Name = "ProviderEditorName", Text = name, Classes = { "materialField" },
                PlaceholderText = "Provider name" };
            nameBox.TextChanging += (_, _) => { name = nameBox.Text ?? ""; if (!creating) UpdateTitle(); HideError(); };
            body.Children.Add(DesktopSettingsPage.Group("General",
                DesktopSettingsPage.IconFieldRow("ProviderEditorGeneralName", LabelIcon, "Provider Name", nameBox)));
        }

        bool responses = protocol == ProviderProtocol.OpenAiResponses;
        var responseRow = DesktopSettingsPage.Switch("ProviderResponses", "Responses API",
            "Use the provider’s /responses endpoint instead of Chat Completions.", DataObjectIcon, () => responses,
            () => { responses = !responses; protocol = responses ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat; });
        bool ShowResponses() => builtIn ? providerName == "OpenAI" :
            protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses;
        var connection = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var urlBox = new TextBox { Name = "ProviderEditorBaseUrl", Text = baseUrl, Classes = { "materialField" },
            FontSize = 14, FontWeight = FontWeight.Normal, Height = 56, Padding = new Thickness(15, 0),
            VerticalContentAlignment = VerticalAlignment.Center, PlaceholderText = "https://..." };
        urlBox.TextChanging += (_, _) => { baseUrl = urlBox.Text ?? ""; HideError(); };
        var connectionRows = new List<Control> { DesktopSettingsPage.IconFieldRow("ProviderEditorConnectionUrl", LinkIcon, "Base URL", urlBox) };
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
            connectionRows.Add(DesktopSettingsPage.IconFieldRow("ProviderEditorConnectionProtocol", DataObjectIcon, "API format", protocolTabs));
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

        var accept = SettingsControls.Action(SaveIcon, "Save");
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
        return display.Length > 0 ? display : "Custom Provider";
    }

    private static string MaskKey(string key) =>
        key.Substring(0, Math.Min(4, key.Length)) + "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022"
        + key.Substring(key.Length - Math.Min(4, key.Length));

    private void RenderKeys()
    {
        var rows = new List<Control>();
        if (keys.Count == 0)
        {
            var empty = DesktopSettingsPage.Empty("ProviderEditorKeysEmpty", "No keys configured for " + KeyDisplayName(), "", KeyIcon);
            empty.MinHeight = 64;
            rows.Add(empty);
        }
        for (int index = 0; index < keys.Count; index++) rows.Add(BuildKeyRow(keys[index], index));
        rows.Add(DesktopSettingsPage.Add("ProviderEditorAddKey", "Add New Key", () => _ = OpenKeyDialogAsync(null)));
        keysHost.Content = DesktopSettingsPage.Group("API Keys", [.. rows]);
    }

    private Button BuildKeyRow(DesktopProviderKeyDraft key, int index)
    {
        bool active = string.Equals(key.Id, activeKeyId, StringComparison.Ordinal);
        var radio = new RadioButton { Name = "ProviderKeyChoice", IsChecked = active, Classes = { "interactionChoice" }, Width = 24, Height = 24,
            MinWidth = 24, MinHeight = 24, Padding = new Thickness(0), IsHitTestVisible = false, Focusable = false,
            VerticalAlignment = VerticalAlignment.Center };
        var labels = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock { Text = key.Name, FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium };
        heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("OnSurface"));
        var masked = new TextBlock { Text = MaskKey(key.Key), FontSize = 14, LineHeight = 18, Padding = new Thickness(0, 0, 2, 0),
            TextTrimming = TextTrimming.CharacterEllipsis };
        masked.Bind(TextBlock.ForegroundProperty, masked.GetResourceObservable("Muted"));
        labels.Children.Add(heading); labels.Children.Add(masked);
        var more = SettingsControls.More("Key options");
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Click += (_, e) => { e.Handled = true; menu(more,
            [new("ProviderEditorKeyEdit" + index, "Edit", EditIcon, () => _ = OpenKeyDialogAsync(key)),
             new("ProviderEditorKeyDelete" + index, "Delete", DeleteIcon, () => _ = ConfirmDeleteKeyAsync(key), Destructive: true)]); };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        grid.Children.Add(radio);
        Grid.SetColumn(labels, 2); grid.Children.Add(labels);
        Grid.SetColumn(more, 3); grid.Children.Add(more);
        var row = new Button { Name = "ProviderEditorKey" + index, Content = grid, Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Classes = { "preview" } };
        row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        AutomationProperties.SetName(row, key.Name);
        row.Click += (_, _) => { if (!active) { activeKeyId = key.Id; RenderKeys(); } };
        return row;
    }

    private async Task OpenKeyDialogAsync(DesktopProviderKeyDraft? existing)
    {
        bool isEdit = existing is not null;
        var dialog = new WebPageDialog(isEdit ? "Edit API Key" : "Add API Key", reduced) { PreferredWidth = 560 };
        var nameBox = new TextBox { Name = "ProviderKeyName", Classes = { "materialField" }, Text = existing?.Name ?? "",
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
        var keyBox = new TextBox { Name = "ProviderKeySecret", Classes = { "materialField" }, Text = existing?.Key ?? "",
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, PasswordChar = '\u2022',
            VerticalContentAlignment = VerticalAlignment.Center };
        var eye = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(SecretEyeIcon) };
        var toggle = new Button { Content = eye, Width = 40, Height = 40, Classes = { "preview", "icon" },
            VerticalAlignment = VerticalAlignment.Center };
        bool visible = false;
        AutomationProperties.SetName(toggle, "Show API key");
        toggle.Click += (_, _) =>
        {
            visible = !visible;
            keyBox.PasswordChar = visible ? '\0' : '\u2022';
            eye.Data = StreamGeometry.Parse(visible ? SecretEyeOffIcon : SecretEyeIcon);
            AutomationProperties.SetName(toggle, visible ? "Hide API key" : "Show API key");
        };
        var keyGrid = new Grid { MinHeight = 56, ColumnDefinitions = new ColumnDefinitions("*,46") };
        keyBox.MinHeight = 0;
        keyGrid.Children.Add(keyBox); Grid.SetColumn(toggle, 1); keyGrid.Children.Add(toggle);
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(new WebOutlinedField("Name (e.g. Workspace)", nameBox, floating: true));
        fields.Children.Add(new WebOutlinedField(KeyDisplayName() + " API Key", keyGrid, floating: true));
        dialog.Section.Children.Add(fields);
        dialog.Footer.MinHeight = 48;
        var cancel = MainWindow.PageDialogAction("Cancel", "CancelProviderKey");
        var confirm = MainWindow.PageDialogAction(isEdit ? "Save" : "Add", "ConfirmProviderKey");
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
        if (await openDialog(dialog, dialog) == "saved") RenderKeys();
    }

    private async Task ConfirmDeleteKeyAsync(DesktopProviderKeyDraft key)
    {
        var dialog = new WebPageDialog("Delete API Key?", reduced);
        var text = new TextBlock { Text = "Are you sure you want to delete '" + key.Name + "'? This action cannot be undone.",
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        dialog.Section.Children.Add(text);
        var cancel = MainWindow.PageDialogAction("Cancel", "CancelProviderKeyDelete");
        var confirm = MainWindow.PageDialogAction("Delete", "ConfirmProviderKeyDelete");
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
        if (await openDialog(dialog, cancel) == "deleted") RenderKeys();
    }

    // ---------------------------------------------------------------- commit

    private void Commit()
    {
        string trimmed = name.Trim();
        if (trimmed.Length == 0) { ShowError("Enter a provider name."); return; }
        if (!builtIn && baseUrl.Trim().Length == 0) { ShowError("Base URL is required."); return; }
        string? failure = save(new DesktopProviderDraft(trimmed, protocol, baseUrl.Trim(), builtIn, [.. keys], activeKeyId));
        if (failure is not null) ShowError(failure);
    }

    private string KeySnapshot() => string.Join('\u001f',
        keys.Select(key => string.Join('\u001e', key.Id, key.Name, key.Key))) + '\u001d' + (activeKeyId ?? "");

    private void ShowError(string message) { error.Text = message; error.IsVisible = true; error.BringIntoView(); }
    private void HideError() { if (error.IsVisible) error.IsVisible = false; }
}
