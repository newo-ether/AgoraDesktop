using System;
using System.Collections.Generic;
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

// Display labels in ProviderProtocol enum order. The protocol IDs are stored separately.
internal static class ProviderProtocolNames
{
    public static readonly string[] Labels = ["OpenAI", "OpenAI Responses", "Anthropic", "Gemini", "Ollama"];
    public static string Label(ProviderProtocol protocol) =>
        (int)protocol >= 0 && (int)protocol < Labels.Length ? Labels[(int)protocol] : Labels[0];
}

// Full-page editor for one provider, mirroring Android's ProviderRemoteEditor: a General group with
// the custom name, a Connection group with base URL and wire format, and an API Keys group. Every
// field is an in-memory draft and Save is the single commit point. The model list is managed on the
// Models page, like the phone.
internal sealed class DesktopProviderEditor : IProviderEditor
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

    private readonly Action saved;
    private readonly IProviderConnectionEdit connectionEdit;
    private readonly ISettingsSurface surface;
    private readonly ProviderModelSync sync;
    private readonly bool reduced;
    private readonly bool creating;
    private readonly bool builtIn;
    private readonly string providerName;
    private readonly string initialName;
    private readonly ProviderProtocol initialProtocol;
    private readonly string initialBaseUrl;
    private string name;
    private string baseUrl;
    private ProviderProtocol protocol;
    private readonly ContentControl keysHost;
    private readonly TextBlock error;
    private bool detached;
    private bool busy;

    public bool IsDirty =>
        !string.Equals(name, initialName, StringComparison.Ordinal) || protocol != initialProtocol
        || !string.Equals(baseUrl, initialBaseUrl, StringComparison.Ordinal) || connectionEdit.KeysChanged;

    public DesktopProviderEditor(DesktopProviderInfo? source, DesktopProviderOption? builtInOption,
        ISettingsSurface surface, ProviderModelSync sync, Action back, Action saved, IProviderConnectionEdit connectionEdit)
    {
        this.saved = saved;
        this.connectionEdit = connectionEdit;
        this.surface = surface;
        this.sync = sync;
        reduced = surface.ReducedMotion;
        builtIn = source?.BuiltIn ?? builtInOption is not null;
        creating = source is null && builtInOption is null;
        providerName = source?.Name ?? builtInOption?.Name ?? "";
        name = providerName;
        protocol = source?.Protocol ?? builtInOption?.Protocol ?? ProviderProtocol.OpenAiChat;
        baseUrl = source?.BaseUrl ?? builtInOption?.BaseUrl ?? "";
        // The phone titles the page after the provider; a custom provider follows the draft name,
        // while the create route keeps the fixed "Custom Provider" heading.
        Page = new DesktopSettingsPage(creating ? UiText.Get("Custom Provider") : providerName, back, () => reduced);
        var body = Page.Body;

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
        accept.Click += async (_, _) => await CommitAsync();
        Page.HeaderActions.Children.Add(accept);
        RenderKeys();
        initialName = name; initialProtocol = protocol; initialBaseUrl = baseUrl;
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

    private void RenderKeys()
    {
        var keys = connectionEdit.Keys;
        var rows = new List<Control>();
        if (keys.Count == 0)
        {
            var empty = DesktopSettingsPage.Empty("ProviderEditorKeysEmpty", UiText.Format("No keys configured for %1$s", KeyDisplayName()), "", KeyIcon);
            empty.MinHeight = 64;
            rows.Add(empty);
        }
        for (int index = 0; index < keys.Count; index++) rows.Add(BuildKeyRow(keys[index], index));
        rows.Add(DesktopSettingsPage.Add("ProviderEditorAddKey", UiText.Get("Add New Key"), () => _ = OpenKeyDialogAsync(null)));
        keysHost.Content = DesktopSettingsPage.Group("API Keys", [.. rows]);
    }

    private Button BuildKeyRow(ProviderKeySummary key, int index)
    {
        bool active = string.Equals(key.Id, connectionEdit.ActiveKeyId, StringComparison.Ordinal);
        var radio = new MaterialRadioButton { Name = "ProviderKeyChoice", IsChecked = active, Width = 24, Height = 24,
            MinWidth = 24, MinHeight = 24, Padding = new Thickness(0), IsHitTestVisible = false, Focusable = false,
            VerticalAlignment = VerticalAlignment.Center };
        var labels = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock { Text = key.Name, FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium };
        heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("OnSurface"));
        var masked = new TextBlock { Text = key.Preview, FontSize = 14, LineHeight = 18, Padding = new Thickness(0, 0, 2, 0),
            TextTrimming = TextTrimming.CharacterEllipsis };
        masked.Bind(TextBlock.ForegroundProperty, masked.GetResourceObservable("Muted"));
        labels.Children.Add(heading); labels.Children.Add(masked);
        var more = SettingsControls.More(UiText.Get("Key options"));
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Click += (_, e) => { e.Handled = true; if (!detached && more.IsLoaded && surface.IsCurrent(Page)) surface.ShowMenu(more,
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
        row.Click += (_, _) => { if (!active && !detached && row.IsLoaded && surface.IsCurrent(Page)) { connectionEdit.Select(key.Id); RenderKeys(); } };
        return row;
    }

    private async Task OpenKeyDialogAsync(ProviderKeySummary? existing)
    {
        if (busy || detached || !surface.IsCurrent(Page) || surface.DialogOpen) return;
        bool isEdit = existing is not null;
        string? value;
        if (existing == null) value = "";
        else
        {
            SetBusy(true);
            try { value = await sync.ReadAsync(() => connectionEdit.ReadForEdit(existing.Id)); }
            catch (Exception)
            {
                if (!detached && surface.IsCurrent(Page)) ShowError(UiText.Get("Could not open the credential store."));
                return;
            }
            finally { SetBusy(false); }
            if (detached || !surface.IsCurrent(Page) || surface.DialogOpen || surface.MenuOpen) return;
        }
        if (value == null) { ShowError(UiText.Get("Failed to submit. Please try again.")); return; }
        var dialog = new MaterialPageDialog(isEdit ? UiText.Get("Edit API Key") : UiText.Get("Add API Key"), reduced) { PreferredWidth = 560 };
        var nameBox = new MaterialTextField { Name = "ProviderKeyName", Text = existing?.Name ?? "",
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
        var keyBox = new MaterialTextField { Name = "ProviderKeySecret", Text = value, IsUndoEnabled = false,
            FontSize = 16, Padding = new Thickness(15), MinHeight = 56, PasswordChar = '\u2022',
            VerticalContentAlignment = VerticalAlignment.Center };
        var eye = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(SecretEyeIcon) };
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
        fields.Children.Add(new MaterialOutlinedField(UiText.Get("Name (e.g. Workspace)"), nameBox, floating: true));
        fields.Children.Add(new MaterialOutlinedField(UiText.Format("%1$s API Key", KeyDisplayName()), keyGrid, floating: true));
        dialog.Section.Children.Add(fields);
        dialog.Footer.MinHeight = 48;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelProviderKey");
        var confirm = MaterialControls.DialogAction(isEdit ? "Save" : "Add", "ConfirmProviderKey");
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(keyBox.Text)) return;
            if (detached || !surface.IsCurrent(Page) || !confirm.IsLoaded) return;
            connectionEdit.ChangeKey(existing?.Id, nameBox.Text.Trim(), keyBox.Text.Trim());
            dialog.Dismiss("saved");
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        value = null;
        try
        {
            if (await surface.ShowAsync(dialog, dialog) == "saved" && !detached && surface.IsCurrent(Page)) RenderKeys();
        }
        finally { keyBox.Text = ""; }
    }

    private async Task ConfirmDeleteKeyAsync(ProviderKeySummary key)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Delete API Key?"), reduced);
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
            if (detached || !surface.IsCurrent(Page) || !confirm.IsLoaded) return;
            connectionEdit.Remove(key.Id);
            dialog.Dismiss("deleted");
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        if (!detached && await surface.ShowAsync(dialog, cancel) == "deleted" && !detached) RenderKeys();
    }

    // ---------------------------------------------------------------- commit

    private void SetBusy(bool value)
    {
        busy = value;
        if (detached) { if (!busy) connectionEdit.Dispose(); return; }
        if (surface.IsCurrent(Page)) Page.HeaderActions.IsEnabled = Page.Body.IsEnabled = !busy;
    }

    private async Task CommitAsync()
    {
        if (busy || detached || !surface.IsCurrent(Page) || surface.DialogOpen) return;
        string trimmed = name.Trim();
        if (trimmed.Length == 0) { ShowError(UiText.Get("Enter a provider name.")); return; }
        if (!builtIn && baseUrl.Trim().Length == 0) { ShowError(UiText.Get("Base URL is required.")); return; }
        var format = protocol;
        string address = baseUrl.Trim();
        if (Page.Draft != null) Page.Draft.Saving = true;
        SetBusy(true);
        try
        {
            await surface.Writes.RunAsync(async () =>
            {
                if (!await Task.Run(() => connectionEdit.TrySave(trimmed, format, address)))
                    throw new InvalidOperationException("Failed to submit. Please try again.");
            });
            if (detached || !surface.IsCurrent(Page)) return;
            Page.Draft = null;
            saved();
        }
        catch (Exception failure)
        {
            if (detached || !surface.IsCurrent(Page)) return;
            ShowError(failure is InvalidOperationException or ArgumentException ? UiText.Get(failure.Message)
                : UiText.Detail(UiText.Get("Could not save"), failure.GetType().Name));
        }
        finally
        {
            if (!detached && Page.Draft != null) Page.Draft.Saving = false;
            SetBusy(false);
        }
    }

    private void ShowError(string message) { error.Text = message; error.IsVisible = true; error.BringIntoView(); }
    private void HideError() { if (error is { IsVisible: true }) error.IsVisible = false; }

    public void Detach()
    {
        detached = true;
        if (!busy) connectionEdit.Dispose();
    }
}
