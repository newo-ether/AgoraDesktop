using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderPromptSettings()
    {
        if (_settingsPage is null || _settingsDestination != "prompts") return;
        var body = _settingsPage.Body; body.Children.Clear();
        try
        {
            var prompts = _runtime.ReadSystemPrompts();
            string? active = _runtime.Settings.Read().Element.TryGetProperty("activeSystemPromptId", out var value) ? value.GetString() : null;
            var rows = new List<Control>();
            if (prompts.Count == 0)
            {
                var empty = DesktopSettingsPage.Empty("SettingsPromptEmpty", UiText.Get("No System Prompts"), UiText.Get("Create custom personalities and instructions"), PromptGeometry);
                rows.Add(empty);
            }
            foreach (var prompt in prompts)
            {
                var definition = _runtime.ReadSystemPromptDefinition(prompt.Id);
                var menu = SettingsControls.More(UiText.Format("More %1$s", prompt.Title));
                menu.Name = "SettingsPromptMore"; menu.Tag = prompt.Id;
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    OpenMessageMenu(menu, [new("PromptEdit", UiText.Get("Edit"), RoundedIcons.Edit, () => OpenPromptEditor(definition)),
                        new("PromptDuplicate", UiText.Get("Duplicate"), RoundedIcons.ContentCopy, () => OpenPromptEditor(definition, duplicate: true)),
                        new("PromptDelete", UiText.Get("Delete"), RoundedIcons.Delete, async () => await DeletePromptAsync(prompt.Id, definition), Destructive: true)]);
                };
                string preview = prompt.Content;
                var raw = JsonNode.Parse(definition.Json)!.AsObject();
                if (raw["systemItems"] is JsonArray items)
                    preview = items.OfType<JsonObject>().Select(item => item["value"]?.GetValue<string>() ?? "").FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? preview;
                var row = DesktopSettingsPage.Row("SettingsPromptRow", prompt.Title, string.IsNullOrWhiteSpace(preview) ? UiText.Get("Empty prompt") : preview.Split('\n')[0].TrimEnd(),
                    PromptGeometry, () =>
                    {
                        try { _runtime.SetDefaultSystemPrompt(prompt.Id); RenderPromptSettings(); RefreshContextUsage(); }
                        catch (Exception error) { Notice(error.Message); }
                    }, menu);
                row.Tag = prompt.Id;
                var grid = (Grid)row.Content!; grid.Children.RemoveAt(0);
                var radio = new MaterialRadioButton { Name = "SettingsPromptChoice", Tag = prompt.Id, IsChecked = prompt.Id == active,
                    Width = 24, Height = 24, MinWidth = 24, MinHeight = 24,
                    Padding = new Thickness(0), IsHitTestVisible = false, Focusable = false };
                grid.Children.Add(radio);
                var summary = ((StackPanel)grid.Children[0]).Children.OfType<TextBlock>().Last();
                summary.MaxLines = 1; summary.TextTrimming = TextTrimming.CharacterEllipsis;
                rows.Add(row);
            }
            rows.Add(DesktopSettingsPage.Add("SettingsPromptAdd", UiText.Get("Add New Prompt"), async () => await AddPromptAsync()));
            body.Children.Add(DesktopSettingsPage.Group("System Prompts", rows.ToArray()));
        }
        catch (Exception error)
        {
            body.Children.Add(DesktopSettingsPage.Row("SettingsPromptRetry", UiText.Get("Retry"), error.Message, SettingsControls.RefreshIcon, RenderPromptSettings));
        }
    }

    private async Task AddPromptAsync()
    {
        if (_pageDialog is not null) return;
        var dialog = new MaterialBottomSheet(UiText.Get("Choose a Template"), ReducedMotion);
        dialog.AddOption("PromptTemplateBlank", UiText.Get("Blank"), UiText.Get("Start with an empty editable system prompt."), RoundedIcons.Add, "blank");
        dialog.AddOption("PromptTemplateDefault", UiText.Get("Default"),
            UiText.Get("Use Agora's default response rules, tool guidance, skill catalog, and active memory."), RoundedIcons.Psychology, "default");
        var choice = await OpenPageDialogAsync(dialog, dialog);
        if (choice is not null && _settingsDestination == "prompts") OpenPromptEditor(builtIn: choice == "default");
    }

    private async Task DeletePromptAsync(string id, JsonObjectPayload expected)
    {
        if (_pageDialog is not null) return;
        var dialog = new WebPageDialog(UiText.Get("Delete System Instruction?"), ReducedMotion);
        var text = new TextBlock { Text = UiText.Format("Are you sure you want to delete '%1$s'? This cannot be undone.", expected.Element.GetProperty("title").GetString()), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        var cancel = MaterialControls.DialogAction("Cancel", "CancelPromptDelete"); var delete = MaterialControls.DialogAction("Delete", "ConfirmPromptDelete");
        delete.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        delete.Click += (_, _) =>
        {
            try { _runtime.DeleteSystemPrompt(id, expected); dialog.Dismiss("deleted"); }
            catch (Exception error) { text.Text = error.Message; }
        };
        dialog.Section.Children.Add(text); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(delete); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel); RenderPromptSettings(); RefreshContextUsage();
    }

    private void OpenPromptEditor(JsonObjectPayload? source = null, bool duplicate = false, bool builtIn = false)
    {
        if (_settingsNavigation is null || _pageDialog is not null) return;
        var draft = DesktopRuntime.CreateSystemPromptDraft(source, duplicate, builtIn, UiText.Language);
        JsonObjectPayload? expected = duplicate ? null : source;
        var editor = new DesktopPromptEditor(draft, source is not null && !duplicate, ReducedMotion,
            () => _ = LeavePromptEditorAsync(), desired =>
            {
                try
                {
                    _runtime.SaveSystemPromptDefinition(desired, expected);
                    NavigateSettings("prompts"); RefreshContextUsage(); return null;
                }
                catch (Exception error) { return error.Message; }
            }, (anchor, actions) => OpenMessageMenu(anchor, actions));
        _promptEditor = editor; _settingsDestination = "prompt-editor"; _settingsPage = editor.Page;
        AddDocumentation(editor.Page, "system-prompts");
        _settingsNavigation.Navigate(editor.Page);
    }

    private DesktopPromptEditor? _promptEditor;
    private async Task LeavePromptEditorAsync()
    {
        var editor = _promptEditor;
        if (editor is null || _pageDialog is not null || _moreMenu is not null) return;
        if (editor.IsDirty)
        {
            var dialog = new WebPageDialog(UiText.Get("Discard Changes?"), ReducedMotion);
            dialog.Section.Children.Add(new TextBlock { Text = UiText.Get("Your changes have not been saved."), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
            var cancel = MaterialControls.DialogAction("Cancel", "CancelPromptDiscard"); var discard = MaterialControls.DialogAction("Discard", "ConfirmPromptDiscard");
            discard.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss(); discard.Click += (_, _) => dialog.Dismiss("discard");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(discard); dialog.Section.Children.Add(dialog.Footer);
            if (await OpenPageDialogAsync(dialog, cancel) != "discard") return;
        }
        if (!ReferenceEquals(_promptEditor, editor)) return;
        _promptEditor = null; NavigateSettings("prompts");
    }
}
