using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private InstructionFileStore InstructionStore(bool skills) => skills ? _runtime.Skills : _runtime.Memories;
    private bool InstructionPageCurrent(DesktopSettingsPage page, bool skills, long epoch) =>
        ReferenceEquals(_settingsPage, page) && _settingsDestination == (skills ? "skills" : "memory") && epoch == _instructionLoadEpoch;

    private DesktopSettingsPage? _observedSkillsPage;

    private void ObserveSkills(DesktopSettingsPage page)
    {
        if (ReferenceEquals(page, _observedSkillsPage)) return;
        _observedSkillsPage = page;
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(page, _settingsPage) || _settingsDestination != "skills") return;
            RefreshContextUsage();
            // An open editor refreshes after dismissal and checks for conflicting writes on save.
            if (!_instructionOperation) _ = RenderInstructionSettingsAsync(true);
        });
        _runtime.Skills.CatalogChanged += Changed;
        page.DetachedFromVisualTree += (_, _) =>
        {
            _runtime.Skills.CatalogChanged -= Changed;
            if (ReferenceEquals(page, _observedSkillsPage)) _observedSkillsPage = null;
        };
    }

    private async Task RenderInstructionSettingsAsync(bool skills)
    {
        var page = _settingsPage;
        if (page is null) return;
        if (skills) ObserveSkills(page);
        long epoch = ++_instructionLoadEpoch;
        var progress = new WebCircularProgress(20, 2, ReducedMotion) { HorizontalAlignment = HorizontalAlignment.Center };
        page.Body.Children.Clear(); page.Body.Children.Add(progress);
        try
        {
            var loaded = await Task.Run(() =>
            {
                var files = InstructionStore(skills).List();
                string active = "";
                if (!skills)
                    try { active = _runtime.ActiveMemory.Read("active_memory"); }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                return (Files: files, Active: active);
            });
            if (!InstructionPageCurrent(page, skills, epoch)) return;
            page.Body.Children.Clear();
            bool Read(string key) => key switch
            {
                "accessSkills" => _runtime.SkillReadEnabled,
                "accessSkillsModify" => _runtime.SkillModifyPreference,
                _ => !_runtime.Settings.Read().Element.TryGetProperty(key, out var value) || value.GetBoolean()
            };
            Button Access(string key, string label, string summary, string icon)
            {
                return DesktopSettingsPage.Switch("InstructionAccess_" + key, label, summary, icon, () => Read(key), () =>
                {
                    try
                    {
                        var next = !Read(key);
                        var modify = _runtime.SkillModifyPreference;
                        _runtime.Settings.Update(root =>
                        {
                            if (key == "accessSkills") root["accessSkillsModify"] ??= modify;
                            root[key] = next;
                        });
                        RefreshContextUsage();
                        _ = RenderInstructionSettingsAsync(skills);
                    }
                    catch (Exception error) { Notice(error.Message); }
                });
            }
            var access = new List<Button>();
            if (skills)
            {
                access.Add(Access("accessSkills", "Read Skills", "Allow the model to list and read saved skills", SkillIcon));
                if (_runtime.SkillReadEnabled)
                    access.Add(Access("accessSkillsModify", "Modify Skills", "Allow the model to create, edit and delete skills", RoundedIcons.Edit));
            }
            else
            {
                access.Add(Access("accessSavedMemories", "Access Saved Memories", "Allow the model to read, create, and edit memory files", DocumentIcon));
                access.Add(Access("accessActiveMemory", "Access Active Memory", "Allow the model to update active memory", ContextSettingsIcon));
            }
            page.Body.Children.Add(DesktopSettingsPage.Group("Access", access.ToArray()));
            if (!skills)
            {
                string summary = string.IsNullOrWhiteSpace(loaded.Active) ? "No active memory set. The model will remember this across all conversations."
                    : loaded.Active[..Math.Min(100, loaded.Active.Length)] + (loaded.Active.Length > 100 ? "..." : "");
                page.Body.Children.Add(DesktopSettingsPage.Group("Active Memory", DesktopSettingsPage.Row("InstructionActiveMemory", "Active Memory Context", summary,
                    ContextSettingsIcon, async () => await EditInstructionAsync(false, "active_memory.md", true))));
            }
            var rows = new List<Button>();
            if (loaded.Files.Count == 0)
            {
                var empty = DesktopSettingsPage.Empty("InstructionEmpty", skills ? "No Skills Yet" : "No memories yet", skills
                    ? "Create a Skill or let the model create one via tool calling" : "Create a memory or let the model create one via tool calling", skills ? SkillIcon : RoundedIcons.Description);
                rows.Add(empty);
            }
            foreach (var file in loaded.Files)
            {
                var menu = MaterialControls.IconButton("InstructionFileMenu", "More", ChatIcon(MoreGeometry, 24), 48);
                menu.Tag = file.Name;
                Avalonia.Automation.AutomationProperties.SetName(menu, "More " + file.Name);
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    OpenMessageMenu(menu, [new("InstructionEdit", "Edit", EditGeometry, async () => await EditInstructionAsync(skills, file.Name)),
                        new("InstructionDelete", "Delete", DeleteGeometry, async () => await DeleteInstructionAsync(skills, file.Name), Destructive: true)]);
                };
                var row = DesktopSettingsPage.Row("InstructionFile", file.Name[..^3], file.Description, skills ? SkillIcon : DocumentIcon,
                    async () => await EditInstructionAsync(skills, file.Name), menu);
                ((WebIcon)((Grid)row.Content!).Children[0]).Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("SoftPrimaryInk"));
                row.Tag = file.Name; rows.Add(row);
            }
            rows.Add(DesktopSettingsPage.Add("InstructionAdd", skills ? "Add Skill" : "Add Memory", async () =>
            {
                if (skills) await AddSkillAsync(); else await EditInstructionAsync(false, null);
            }));
            page.Body.Children.Add(DesktopSettingsPage.Group(skills ? "Saved Skills" : "Saved Memories", rows.ToArray()));
        }
        catch (Exception error)
        {
            if (!InstructionPageCurrent(page, skills, epoch)) return;
            page.Body.Children.Clear();
            page.Body.Children.Add(DesktopSettingsPage.Row("InstructionRetry", "Retry", error.Message, SettingsControls.RefreshIcon,
                () => _ = RenderInstructionSettingsAsync(skills)));
        }
    }

    private async Task EditInstructionAsync(bool skills, string? name, bool active = false)
    {
        if (_instructionOperation || _pageDialog is not null) return;
        _instructionOperation = true;
        var page = _settingsPage;
        long epoch = _instructionLoadEpoch;
        StoredInstructionFile? expected = null;
        var store = active ? _runtime.ActiveMemory : InstructionStore(skills);
        try
        {
            if (name is not null)
                try { expected = await Task.Run(() => store.ReadFile(name)); }
                catch (FileNotFoundException) when (active) { }
                catch (DirectoryNotFoundException) when (active) { }
            if (page is null || !InstructionPageCurrent(page, skills, epoch) || _pageDialog is not null) return;
            var dialog = new WebPageDialog(active ? "Edit Active Memory" : name is null ? skills ? "Add Skill" : "Add Memory" : skills ? "Edit Skill" : "Edit Memory", ReducedMotion);
            var fields = new StackPanel { Spacing = 12 };
            if (active)
            {
                var note = new TextBlock { Text = "This content is included in every API call. Write facts, preferences, or context the model should always remember.",
                    FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
                note.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SubtitleInk"));
                fields.Children.Add(note);
            }
            TextBox Field(string fieldName, string? text, string label, bool multiline = false)
            {
                var input = new TextBox { Name = fieldName, Text = text ?? "", Classes = { "preview" }, FontSize = multiline ? 12 : 16, LineHeight = multiline ? 16 : 24,
                    FontFamily = multiline ? FontFamily.Parse("Consolas") : FontFamily, Padding = new Thickness(16), MinHeight = multiline ? name is null ? 150 : 200 : 56,
                    MaxHeight = multiline ? 400 : double.PositiveInfinity, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center };
                var field = new WebOutlinedField(UiText.Get(label), input);
                fields.Children.Add(field); return input;
            }
            var fileName = active ? null : Field("InstructionName", expected?.Name[..^3], skills ? "File name" : "Title");
            var description = active ? null : Field("InstructionDescription", expected?.Description, "Description");
            var content = Field("InstructionContent", expected?.Content, skills ? "Instructions" : "Content", true);
            var errorText = new TextBlock { Name = "InstructionEditorError", FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, IsVisible = false };
            errorText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Error")); fields.Children.Add(errorText);
            var viewport = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            void Resize() => viewport.MaxHeight = Math.Max(0, ClientSize.Height - 230);
            Resize(); EventHandler<SizeChangedEventArgs> resized = (_, _) => Resize(); SizeChanged += resized;
            var cancel = PageDialogAction("Cancel", "CancelInstructionEditor");
            var save = PageDialogAction(name is null ? "Create" : "Save", "SaveInstructionEditor");
            save.IsEnabled = active || !string.IsNullOrWhiteSpace(fileName?.Text);
            if (fileName is not null) fileName.TextChanging += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(fileName.Text);
            cancel.Click += (_, _) => dialog.Dismiss();
            save.Click += async (_, _) =>
            {
                if (!dialog.CanDismiss) return;
                var desired = new StoredInstructionFile(active ? "active_memory.md" : fileName!.Text!.Trim(), content.Text ?? "", description?.Text ?? "");
                dialog.CanDismiss = false; fields.IsEnabled = save.IsEnabled = cancel.IsEnabled = false;
                try
                {
                    await Task.Run(() => { if (expected is null) store.Create(desired.Name, desired.Content, desired.Description); else store.Save(expected, desired); });
                    dialog.CanDismiss = true; dialog.Dismiss("saved");
                }
                catch (Exception error)
                {
                    errorText.Text = error.Message; errorText.IsVisible = true;
                    dialog.CanDismiss = true; fields.IsEnabled = save.IsEnabled = cancel.IsEnabled = true;
                }
            };
            dialog.Section.Children.Add(viewport); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
            try { await OpenPageDialogAsync(dialog, dialog); }
            finally { SizeChanged -= resized; }
        }
        catch (Exception error) { Notice(error.Message); }
        finally
        {
            _instructionOperation = false;
            if (_settingsDestination == (skills ? "skills" : "memory")) await RenderInstructionSettingsAsync(skills);
        }
    }

    private async Task DeleteInstructionAsync(bool skills, string name)
    {
        if (_instructionOperation || _pageDialog is not null) return;
        _instructionOperation = true;
        try
        {
            var dialog = new WebPageDialog(skills ? "Delete Skill?" : "Delete Memory?", ReducedMotion);
            var message = new TextBlock { Text = UiText.Get("Are you sure you want to delete '%1$s'? This cannot be undone.").Replace("%1$s", name), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            var cancel = PageDialogAction("Cancel", "CancelInstructionDelete");
            var delete = PageDialogAction("Delete", "ConfirmInstructionDelete"); delete.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss();
            delete.Click += async (_, _) =>
            {
                if (!dialog.CanDismiss) return;
                dialog.CanDismiss = false; delete.IsEnabled = cancel.IsEnabled = false;
                try { await Task.Run(() => InstructionStore(skills).Delete(name)); dialog.CanDismiss = true; dialog.Dismiss("deleted"); }
                catch (Exception error) { message.Text = error.Message; dialog.CanDismiss = true; delete.IsEnabled = cancel.IsEnabled = true; }
            };
            dialog.Section.Children.Add(message); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(delete); dialog.Section.Children.Add(dialog.Footer);
            await OpenPageDialogAsync(dialog, dialog);
        }
        finally
        {
            _instructionOperation = false;
            if (_settingsDestination == (skills ? "skills" : "memory")) await RenderInstructionSettingsAsync(skills);
        }
    }
}
