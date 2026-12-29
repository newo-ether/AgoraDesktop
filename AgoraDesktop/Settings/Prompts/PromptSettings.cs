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

internal sealed class PromptSettings(ISystemPromptCatalog catalog, DesktopSettingsStore settings, IPromptSettingsHost surface, DesktopSettingsPage page)
{
    public void Render()
    {
        if (!surface.IsCurrent(page)) return;
        var body = page.Body; body.Children.Clear();
        try
        {
            var prompts = catalog.ReadSystemPrompts();
            string? active = settings.Read().Element.TryGetProperty("activeSystemPromptId", out var value) ? value.GetString() : null;
            var rows = new List<Control>();
            if (prompts.Count == 0)
            {
                var empty = DesktopSettingsPage.Empty("SettingsPromptEmpty", UiText.Get("No System Prompts"), UiText.Get("Create custom personalities and instructions"), RoundedIcons.Psychology);
                rows.Add(empty);
            }
            foreach (var prompt in prompts)
            {
                var definition = catalog.ReadSystemPromptDefinition(prompt.Id);
                var menu = SettingsControls.More(UiText.Format("More %1$s", prompt.Title));
                menu.Name = "SettingsPromptMore"; menu.Tag = prompt.Id;
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!surface.IsCurrent(page) || !menu.IsLoaded) return;
                    surface.ShowMenu(menu, [new("PromptEdit", UiText.Get("Edit"), RoundedIcons.Edit, () => OpenPromptEditor(definition)),
                        new("PromptDuplicate", UiText.Get("Duplicate"), RoundedIcons.ContentCopy, () => OpenPromptEditor(definition, duplicate: true)),
                        new("PromptDelete", UiText.Get("Delete"), RoundedIcons.Delete, async () => await DeletePromptAsync(prompt.Id, definition), Destructive: true)]);
                };
                string preview = prompt.Content;
                var raw = JsonNode.Parse(definition.Json)!.AsObject();
                if (raw["systemItems"] is JsonArray items)
                    preview = items.OfType<JsonObject>().Select(item => item["value"]?.GetValue<string>() ?? "").FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? preview;
                var row = DesktopSettingsPage.Row("SettingsPromptRow", prompt.Title, string.IsNullOrWhiteSpace(preview) ? UiText.Get("Empty prompt") : preview.Split('\n')[0].TrimEnd(),
                    RoundedIcons.Psychology, () =>
                    {
                        if (!surface.IsCurrent(page)) return;
                        try { catalog.SetDefaultSystemPrompt(prompt.Id); Render(); surface.InstructionsChanged(); }
                        catch (Exception error) { surface.Notice(error.Message); }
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
            body.Children.Add(DesktopSettingsPage.Row("SettingsPromptRetry", UiText.Get("Retry"), error.Message, SettingsControls.RefreshIcon, Render));
        }
    }

    private async Task AddPromptAsync()
    {
        if (!surface.IsCurrent(page) || surface.DialogOpen) return;
        var dialog = new MaterialBottomSheet(UiText.Get("Choose a Template"), surface.ReducedMotion);
        dialog.AddOption("PromptTemplateBlank", UiText.Get("Blank"), UiText.Get("Start with an empty editable system prompt."), RoundedIcons.Add, "blank");
        dialog.AddOption("PromptTemplateDefault", UiText.Get("Default"),
            UiText.Get("Use Agora's default response rules, tool guidance, skill catalog, and active memory."), RoundedIcons.Psychology, "default");
        var choice = await surface.ShowAsync(dialog, dialog);
        if (choice is not null && surface.IsCurrent(page)) OpenPromptEditor(builtIn: choice == "default");
    }

    private async Task DeletePromptAsync(string id, JsonObjectPayload expected)
    {
        if (!surface.IsCurrent(page) || surface.DialogOpen) return;
        var dialog = new WebPageDialog(UiText.Get("Delete System Instruction?"), surface.ReducedMotion);
        var text = new TextBlock { Text = UiText.Format("Are you sure you want to delete '%1$s'? This cannot be undone.", expected.Element.GetProperty("title").GetString()), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        var cancel = MaterialControls.DialogAction("Cancel", "CancelPromptDelete"); var delete = MaterialControls.DialogAction("Delete", "ConfirmPromptDelete");
        delete.Bind(Button.ForegroundProperty, delete.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        delete.Click += (_, _) =>
        {
            if (!surface.IsCurrent(page) || !dialog.IsLoaded) return;
            try { catalog.DeleteSystemPrompt(id, expected); dialog.Dismiss("deleted"); }
            catch (Exception error) { text.Text = error.Message; }
        };
        dialog.Section.Children.Add(text); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(delete); dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, cancel); Render(); surface.InstructionsChanged();
    }

    private void OpenPromptEditor(JsonObjectPayload? source = null, bool duplicate = false, bool builtIn = false)
    {
        if (!surface.IsCurrent(page) || surface.DialogOpen) return;
        var draft = DesktopRuntime.CreateSystemPromptDraft(source, duplicate, builtIn, UiText.Language);
        JsonObjectPayload? expected = duplicate ? null : source;
        DesktopPromptEditor? editor = null;
        editor = new DesktopPromptEditor(draft, source is not null && !duplicate, surface.ReducedMotion,
            () => _ = LeavePromptEditorAsync(), desired =>
            {
                try
                {
                    if (_promptEditor != editor || editor == null || !surface.IsCurrent(editor.Page)) return null;
                    catalog.SaveSystemPromptDefinition(desired, expected);
                    surface.ReturnToPrompts(); surface.InstructionsChanged(); return null;
                }
                catch (Exception error) { return error.Message; }
            }, (anchor, actions) => surface.ShowMenu(anchor, actions));
        _promptEditor = editor;
        surface.ShowPromptEditor(editor.Page);
    }

    private DesktopPromptEditor? _promptEditor;
    private async Task LeavePromptEditorAsync()
    {
        var editor = _promptEditor;
        if (editor is null || !surface.IsCurrent(editor.Page) || surface.DialogOpen || surface.MenuOpen) return;
        if (editor.IsDirty)
        {
            var dialog = new WebPageDialog(UiText.Get("Discard Changes?"), surface.ReducedMotion);
            dialog.Section.Children.Add(new TextBlock { Text = UiText.Get("Your changes have not been saved."), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
            var cancel = MaterialControls.DialogAction("Cancel", "CancelPromptDiscard"); var discard = MaterialControls.DialogAction("Discard", "ConfirmPromptDiscard");
            discard.Bind(Button.ForegroundProperty, discard.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss(); discard.Click += (_, _) => dialog.Dismiss("discard");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(discard); dialog.Section.Children.Add(dialog.Footer);
            if (await surface.ShowAsync(dialog, cancel) != "discard") return;
        }
        if (!ReferenceEquals(_promptEditor, editor) || !surface.IsCurrent(editor.Page)) return;
        _promptEditor = null; surface.ReturnToPrompts();
    }
}
