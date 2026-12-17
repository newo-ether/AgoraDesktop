using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private string _managementParent = "";

    private static TextBox ManagementInput(string name, string? value = null, bool multi = false, bool secret = false)
        => new() { Name = name, Text = value ?? "", Classes = { "materialField" },
            PasswordChar = secret ? '●' : '\0', AcceptsReturn = multi,
            TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MinHeight = multi ? 104 : 56, MaxHeight = multi ? 240 : 56, FontSize = 16,
            VerticalContentAlignment = multi ? VerticalAlignment.Top : VerticalAlignment.Center };

    private static Control Field(string label, string icon, TextBox input)
        => Page.IconFieldRow(input.Name + "Field", icon, label, input);

    private void EditManagement(string parent, string title, Action<Page> build, Func<Task> save,
        Func<Task>? delete = null)
    {
        if (_settingsNavigation is null || _settingsDestination != parent) return;
        var page = new Page(title, () => NavigateSettings(parent), () => ReducedMotion);
        var error = new TextBlock { Name = "SettingsEditorError", IsVisible = false, TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        bool busy = false;
        async Task Submit(bool remove)
        {
            if (busy || !ReferenceEquals(_settingsPage, page)) return;
            busy = true;
            try
            {
                if (remove)
                {
                    var confirm = new WebPageDialog("Delete " + title + "?", ReducedMotion);
                    var cancel = PageDialogAction("Cancel", "CancelDelete");
                    var accept = PageDialogAction("Delete", "ConfirmDelete");
                    cancel.Click += (_, _) => confirm.Dismiss();
                    accept.Click += (_, _) => confirm.Dismiss("delete");
                    confirm.Footer.Children.Add(cancel); confirm.Footer.Children.Add(accept);
                    confirm.Section.Children.Add(confirm.Footer);
                    if (await OpenPageDialogAsync(confirm, cancel) != "delete" || !ReferenceEquals(page, _settingsPage)) return;
                }
                await (remove ? delete!() : save());
                RefreshContextUsage();
                if (ReferenceEquals(page, _settingsPage)) NavigateSettings(parent);
            }
            catch (Exception failure)
            {
                error.Text = failure is System.Text.Json.JsonException ? "Enter a JSON array of strings." : failure.Message;
                error.IsVisible = true;
                page.Viewport.Offset = default;
            }
            finally { busy = false; }
        }
        void Header(string label, string icon, bool remove)
        {
            var button = SettingsControls.Action(icon, label);
            button.Name = "SettingsEditor" + label;
            button.Click += async (_, _) => await Submit(remove);
            page.HeaderActions.Children.Add(button);
        }
        if (delete is not null) Header("Delete", RoundedIcons.Delete, true);
        Header("Save", RoundedIcons.Save, false);
        page.Body.Children.Add(error);
        build(page);
        _managementParent = parent;
        _settingsDestination = "management-editor";
        _settingsPage = page;
        _settingsNavigation.Navigate(page, true, RestoreSettingsFocus);
    }

    private async Task PickSettingsModelAsync(string title, string? selected, bool current, Action<string?> apply)
    {
        var dialog = new WebPageDialog(title, ReducedMotion);
        var list = new StackPanel();
        void Choice(string? id, string label)
        {
            var item = new RadioButton { Name = "SettingsModelChoice", Content = label, Tag = id, IsChecked = id == selected,
                Classes = { "interactionChoice" }, MinHeight = 48, HorizontalAlignment = HorizontalAlignment.Stretch };
            item.Click += (_, _) => dialog.Dismiss(id ?? "");
            list.Children.Add(item);
        }
        if (current) Choice(null, "Use Current Model");
        foreach (var choice in _runtime.ReadChatModels(null).Choices) Choice(choice.Reference.Prefixed, choice.Label);
        if (list.Children.Count == 0) list.Children.Add(new TextBlock { Text = "Enable a model in Models first." });
        var cancel = PageDialogAction("Cancel", "CancelModelChoice");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = list, MaxHeight = Math.Max(100, ClientSize.Height - 280) });
        dialog.Footer.Children.Add(cancel); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, list.Children.OfType<RadioButton>().FirstOrDefault() ?? (Control)cancel) is { } model)
        {
            try { apply(model.Length == 0 ? null : model); }
            catch (Exception failure) { Notice(failure.Message); }
        }
    }

    private void RenderTitleSettings()
    {
        if (_settingsPage is not { } page || _settingsDestination != "titlegen") return;
        page.Body.Children.Clear();
        Control Toggle(string key, string title, string summary, string icon, Func<bool> read) =>
            Page.Switch("Setting" + key, title, summary, icon, read, () =>
            {
                try { bool next = !read(); _runtime.Settings.Update(root => root[key] = next); RenderTitleSettings(); }
                catch (Exception failure) { Notice(failure.Message); }
            }, independentSwitch: true);
        var rows = new System.Collections.Generic.List<Control> {
            Toggle("titleGenerationEnabled", "Auto-Generate Title", "Generate a title after the first response",
                RoundedIcons.Edit, () => _runtime.AutoGenerateTitle)
        };
        if (_runtime.AutoGenerateTitle)
        {
            var selected = _runtime.TitleModel;
            string label = selected is null ? "Use Current Model" : _runtime.ReadModelNames().Label(selected);
            rows.Add(Page.Row("SettingsTitleModel", UiText.Get("Title Model"), selected == null ? UiText.Get(label) : label, RoundedIcons.Layers,
                async () => await PickSettingsModelAsync("Select Title Model", selected, true, value =>
                {
                    _runtime.Settings.Update(root => { if (value is null) root.Remove("titleGenerationModel"); else root["titleGenerationModel"] = value; });
                    RenderTitleSettings();
                })));
        }
        rows.Add(Toggle("titleGenerationNotificationsEnabled", "Show Title Generation Notifications",
            "Show progress and result messages while generating titles", NotificationIcon, () => _runtime.TitleNotifications));
        page.Body.Children.Add(Page.Group("Title Generation", rows.ToArray()));
        page.Body.Children.Add(Page.Group("Advanced", Page.PromptRow("SettingsTitlePrompt", "Title Prompt",
            "System instruction used when generating conversation titles", _runtime.TitlePrompt,
            async () => await EditSettingPromptAsync("TitlePrompt", "Title Prompt", _runtime.TitlePrompt, value =>
            {
                _runtime.Settings.Update(root =>
                {
                    if (string.IsNullOrWhiteSpace(value) || value == DesktopRuntime.DefaultTitlePrompt) root.Remove("titleGenerationPrompt");
                    else root["titleGenerationPrompt"] = value;
                });
                RenderTitleSettings();
            }))));
    }

    private async Task EditSettingPromptAsync(string name, string title, string initial, Action<string> apply, bool required = false)
    {
        var dialog = new WebPageDialog(title, ReducedMotion);
        var input = new TextBox { Name = name, Text = initial, FontSize = 16, LineHeight = 24, VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 180, MaxHeight = Math.Clamp(ClientSize.Height - 260, 180, 320),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(16), Classes = { "preview" } };
        var save = PageDialogAction("Save", "Save" + name);
        var cancel = PageDialogAction("Cancel", "Cancel" + name);
        if (required)
        {
            save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            input.TextChanging += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) =>
        {
            try { apply(input.Text ?? ""); dialog.Dismiss("saved"); }
            catch (Exception failure) { Notice(failure.Message); }
        };
        dialog.Section.Children.Add(new WebOutlinedField(UiText.Get("Prompt"), input));
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, input);
    }

    private const string NotificationIcon = RoundedIcons.Notifications;
}
