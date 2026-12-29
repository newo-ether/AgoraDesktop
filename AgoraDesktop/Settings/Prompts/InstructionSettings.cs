using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class InstructionSettings(DesktopSettingsPage page, bool skills, InstructionFileStore files,
    InstructionFileStore activeMemory, DesktopSettingsStore preferences, IPromptSettingsHost surface, SettingsWrites writes)
{
    private long revision;
    public bool Busy { get; private set; }
    private bool Current(long request) => request == revision && surface.IsCurrent(page);

    public Task OpenAsync()
    {
        if (skills)
        {
            void Changed() => Dispatcher.UIThread.Post(() =>
            {
                if (!surface.IsCurrent(page)) return;
                surface.InstructionsChanged();
                if (!Busy) _ = RenderAsync();
            });
            files.CatalogChanged += Changed;
            page.DetachedFromVisualTree += (_, _) => files.CatalogChanged -= Changed;
        }
        return RenderAsync();
    }

    private StackPanel InstructionAccessGroup()
    {
        Button Access(string key, string title, string summary, string icon)
        {
            bool Read() => preferences.Read().Element.TryGetProperty(key, out var saved) ? saved.GetBoolean() : key != "accessSkills";
            return DesktopSettingsPage.Switch("InstructionAccess_" + key, title, summary, icon, Read, () =>
            {
                try
                {
                    if (!surface.IsCurrent(page)) return;
                    var next = !Read();
                    preferences.Update(root =>
                    {
                        root[key] = next;
                        // Keep an existing read-only grant until the user explicitly changes access.
                        if (key == "accessSkills") root["accessSkillsModify"] = next;
                    });
                    surface.InstructionsChanged();
                }
                catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
            }, independentSwitch: true);
        }
        return skills
            ? DesktopSettingsPage.Group("Access",
                Access("accessSkills", "Access Saved Skills", "Allow the model to read, create, and edit skill files", RoundedIcons.Extension))
            : DesktopSettingsPage.Group("Access",
                Access("accessSavedMemories", "Access Saved Memories", "Allow the model to read, create, and edit memory files", RoundedIcons.Description),
                Access("accessActiveMemory", "Access Active Memory", "Allow the model to update active memory", RoundedIcons.Memory));
    }

    private async Task RenderAsync()
    {
        if (!surface.IsCurrent(page)) return;
        long epoch = ++revision;
        if (page.Body.Children.Count == 0 || !skills)
        {
            page.Body.Children.Clear();
            page.Body.Children.Add(InstructionAccessGroup());
            var loading = new Border { MinHeight = 64, Child = new WebCircularProgress(20, 2, surface.ReducedMotion)
                { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            loading.Bind(Border.BackgroundProperty, loading.GetResourceObservable("Tonal1"));
            var add = DesktopSettingsPage.Add("InstructionAdd", skills ? UiText.Get("Add Skill") : UiText.Get("Add Memory"), () => { });
            add.IsEnabled = false;
            page.Body.Children.Add(DesktopSettingsPage.Group(skills ? "Saved Skills" : "Saved Memories", loading, add));
        }
        try
        {
            var loaded = await Task.Run(() =>
            {
                var entries = files.List();
                string active = "";
                if (!skills)
                    try { active = activeMemory.Read("active_memory"); }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                return (Files: entries, Active: active);
            });
            if (!Current(epoch)) return;
            page.Body.Children.RemoveRange(1, page.Body.Children.Count - 1);
            if (!skills)
            {
                string summary = string.IsNullOrWhiteSpace(loaded.Active) ? UiText.Get("No active memory set. The model will remember this across all conversations.")
                    : loaded.Active[..Math.Min(100, loaded.Active.Length)] + (loaded.Active.Length > 100 ? "..." : "");
                page.Body.Children.Add(DesktopSettingsPage.Group("Active Memory", DesktopSettingsPage.Row("InstructionActiveMemory", UiText.Get("Active Memory Context"), summary,
                    RoundedIcons.Memory, async () => await EditInstructionAsync(epoch, "active_memory.md", true))));
            }
            var rows = new List<Control>();
            if (loaded.Files.Count == 0)
            {
                var empty = DesktopSettingsPage.Empty("InstructionEmpty", UiText.Get(skills ? "No Skills Yet" : "No memories yet"),
                    UiText.Get(skills ? "Create a Skill or let the model create one via tool calling" : "Create a memory or let the model create one via tool calling"),
                    skills ? RoundedIcons.Extension : RoundedIcons.Layers);
                rows.Add(empty);
            }
            foreach (var file in loaded.Files)
            {
                var menu = MaterialControls.IconButton("InstructionFileMenu", UiText.Get("More"), SettingsControls.Glyph(RoundedIcons.MoreVert, 24), 48);
                menu.Bind(Button.ForegroundProperty, menu.GetResourceObservable("Muted"));
                menu.Tag = file.Name;
                Avalonia.Automation.AutomationProperties.SetName(menu, UiText.Format("More %1$s", file.Name));
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!Current(epoch)) return;
                    surface.ShowMenu(menu, [new("InstructionEdit", UiText.Get("Edit"), RoundedIcons.Edit, async () => await EditInstructionAsync(epoch, file.Name)),
                        new("InstructionDelete", UiText.Get("Delete"), RoundedIcons.Delete, async () => await DeleteInstructionAsync(epoch, file.Name), Destructive: true)]);
                };
                var row = DesktopSettingsPage.Row("InstructionFile", file.Name[..^3], file.Description, skills ? RoundedIcons.Extension : RoundedIcons.Description,
                    async () => await EditInstructionAsync(epoch, file.Name), menu);
                ((WebIcon)((Grid)row.Content!).Children[0]).Bind(WebIcon.ForegroundProperty, row.GetResourceObservable("SoftPrimaryInk"));
                if (skills)
                {
                    // Compose exposes the skill actions through the overflow button only.
                    var layout = (Grid)row.Content!;
                    row.Content = null;
                    var item = new Border { Name = "InstructionFile", Tag = file.Name, Child = layout, Padding = row.Padding };
                    item.Bind(Border.BackgroundProperty, item.GetResourceObservable("Tonal1"));
                    rows.Add(item);
                }
                else { row.Tag = file.Name; rows.Add(row); }
            }
            rows.Add(DesktopSettingsPage.Add("InstructionAdd", skills ? UiText.Get("Add Skill") : UiText.Get("Add Memory"), async () =>
            {
                if (skills) await AddSkillAsync(epoch); else await EditInstructionAsync(epoch, null);
            }));
            page.Body.Children.Add(DesktopSettingsPage.Group(skills ? "Saved Skills" : "Saved Memories", rows.ToArray()));
        }
        catch (Exception error)
        {
            if (!Current(epoch)) return;
            page.Body.Children.RemoveRange(1, page.Body.Children.Count - 1);
            page.Body.Children.Add(DesktopSettingsPage.Row("InstructionRetry", UiText.Get("Retry"), error.Message, SettingsControls.RefreshIcon,
                () => _ = RenderAsync()));
        }
    }

    private async Task EditInstructionAsync(long epoch, string? name, bool active = false)
    {
        if (!Current(epoch) || Busy || surface.DialogOpen) return;
        Busy = true;
        StoredInstructionFile? expected = null;
        var store = active ? activeMemory : files;
        try
        {
            if (name is not null)
                try { expected = await Task.Run(() => store.ReadFile(name)); }
                catch (FileNotFoundException) when (active) { }
                catch (DirectoryNotFoundException) when (active) { }
            if (!Current(epoch) || surface.DialogOpen) return;
            var dialog = new WebPageDialog(UiText.Get(active ? "Edit Active Memory" : name is null ? skills ? "Add Skill" : "Add Memory" : skills ? "Edit Skill" : "Edit Memory"), surface.ReducedMotion);
            var fields = new StackPanel { Spacing = skills ? 4 : 12 };
            if (active)
            {
                var note = new TextBlock { Text = UiText.Get("This content is included in every API call. Write facts, preferences, or context the model should always remember."),
                    FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
                note.Bind(TextBlock.ForegroundProperty, note.GetResourceObservable("SubtitleInk"));
                fields.Children.Add(note);
            }
            TextBox Field(string fieldName, string? text, string label, bool multiline = false)
            {
                var input = new MaterialPlainTextField { Name = fieldName, Text = text ?? "", FontSize = multiline ? skills ? 12 : 11 : 16, LetterSpacing = multiline && !skills ? .4 : 0, LineHeight = multiline ? 16 : 24,
                    FontFamily = multiline ? AgoraFontCollection.Code : page.Heading.FontFamily, Padding = new Thickness(16), MinHeight = multiline ? name is null ? 150 : 200 : 56,
                    MaxHeight = multiline && name is not null ? 400 : double.PositiveInfinity, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center };
                var field = new WebOutlinedField(UiText.Get(label), input, floating: skills);
                if (skills && multiline)
                {
                    // A multiline field places its resting label on the first text line.
                    var caption = (Border)field.Children[^1];
                    void MoveLabel()
                    {
                        if (input.IsKeyboardFocusWithin || !string.IsNullOrEmpty(input.Text)) return;
                        caption.VerticalAlignment = VerticalAlignment.Top;
                        caption.Margin = new Thickness(12, 16, 0, 0);
                    }
                    input.TextChanging += (_, _) => MoveLabel();
                    input.PropertyChanged += (_, args) => { if (args.Property == InputElement.IsKeyboardFocusWithinProperty) MoveLabel(); };
                    MoveLabel();
                }
                fields.Children.Add(field); return input;
            }
            var fileName = active ? null : Field("InstructionName", expected?.Name[..^3], skills ? "File name" : "Title");
            var description = active ? null : Field("InstructionDescription", expected?.Description, UiText.Get("Description"));
            var content = Field("InstructionContent", expected?.Content, skills ? UiText.Get("Instructions") : UiText.Get("Content"), true);
            var errorText = new TextBlock { Name = "InstructionEditorError", FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, IsVisible = false };
            errorText.Bind(TextBlock.ForegroundProperty, errorText.GetResourceObservable("Error")); fields.Children.Add(errorText);
            var viewport = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            void Resize() => viewport.MaxHeight = Math.Max(0, surface.ClientHeight - 230);
            Resize(); EventHandler<SizeChangedEventArgs> resized = (_, _) => Resize(); page.SizeChanged += resized;
            var cancel = MaterialControls.DialogAction("Cancel", "CancelInstructionEditor");
            var save = MaterialControls.DialogAction(name is null ? "Create" : "Save", "SaveInstructionEditor");
            save.IsEnabled = active || !string.IsNullOrWhiteSpace(fileName?.Text);
            if (fileName is not null) fileName.TextChanging += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(fileName.Text);
            cancel.Click += (_, _) => dialog.Dismiss();
            save.Click += async (_, _) =>
            {
                if (!Current(epoch) || !dialog.IsLoaded || !dialog.CanDismiss) return;
                var desired = new StoredInstructionFile(active ? "active_memory.md" : fileName!.Text!.Trim(), content.Text ?? "", description?.Text ?? "");
                dialog.CanDismiss = false; fields.IsEnabled = save.IsEnabled = cancel.IsEnabled = false;
                try
                {
                    await writes.RunAsync(() => Task.Run(() => { if (expected is null) store.Create(desired.Name, desired.Content, desired.Description); else store.Save(expected, desired); }));
                    dialog.CanDismiss = true; dialog.Dismiss("saved");
                }
                catch (Exception error)
                {
                    errorText.Text = error.Message; errorText.IsVisible = true;
                    dialog.CanDismiss = true; fields.IsEnabled = save.IsEnabled = cancel.IsEnabled = true;
                }
            };
            dialog.Section.Children.Add(viewport); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
            try { await surface.ShowAsync(dialog, dialog); }
            finally { page.SizeChanged -= resized; }
        }
        catch (Exception error) { if (Current(epoch)) surface.Notice(error.Message); }
        finally
        {
            Busy = false;
            if (Current(epoch)) await RenderAsync();
        }
    }

    private async Task DeleteInstructionAsync(long epoch, string name)
    {
        if (!Current(epoch) || Busy || surface.DialogOpen) return;
        Busy = true;
        try
        {
            var snapshot = await Task.Run(() => files.WithSnapshot(() => (File: files.ReadFile(name), Ticks: files.ModifiedTicks(name))));
            if (!Current(epoch)) return;
            var dialog = new WebPageDialog(UiText.Get(skills ? "Delete Skill?" : "Delete Memory?"), surface.ReducedMotion);
            var message = new TextBlock { Text = UiText.Get("Are you sure you want to delete '%1$s'? This cannot be undone.").Replace("%1$s", name), FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            var cancel = MaterialControls.DialogAction("Cancel", "CancelInstructionDelete");
            var delete = MaterialControls.DialogAction("Delete", "ConfirmInstructionDelete"); delete.Bind(Button.ForegroundProperty, delete.GetResourceObservable("Error"));
            cancel.Click += (_, _) => dialog.Dismiss();
            delete.Click += async (_, _) =>
            {
                if (!Current(epoch) || !dialog.IsLoaded || !dialog.CanDismiss) return;
                dialog.CanDismiss = false; delete.IsEnabled = cancel.IsEnabled = false;
                try { await writes.RunAsync(() => Task.Run(() => files.Delete(snapshot.File, snapshot.Ticks))); dialog.CanDismiss = true; dialog.Dismiss("deleted"); }
                catch (Exception error) { message.Text = error.Message; dialog.CanDismiss = true; delete.IsEnabled = cancel.IsEnabled = true; }
            };
            dialog.Section.Children.Add(message); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(delete); dialog.Section.Children.Add(dialog.Footer);
            await surface.ShowAsync(dialog, dialog);
        }
        catch (Exception error) { if (Current(epoch)) surface.Notice(error.Message); }
        finally
        {
            Busy = false;
            if (Current(epoch)) await RenderAsync();
        }
    }

    private async Task AddSkillAsync(long epoch)
    {
        if (Busy || surface.DialogOpen || !Current(epoch)) return;
        Busy = true;
        string? choice = null;
        try
        {
            var dialog = new MaterialBottomSheet("Add Skill", surface.ReducedMotion);
            dialog.AddOption("ImportSkillMarkdown", "From Markdown File", "Import an existing Markdown skill file.", RoundedIcons.Description, "import");
            dialog.AddOption("CreateSkillManually", "Create Manually", "Create a skill with a name, description, and instructions.", RoundedIcons.Edit, "create");
            choice = await surface.ShowAsync(dialog, dialog);
            if (!Current(epoch)) return;
            if (choice == "import")
            {
                if (TopLevel.GetTopLevel(page) is not { } owner) return;
                await SkillImport.PickAsync(owner.StorageProvider, files, writes, () => Current(epoch));
            }
        }
        catch (Exception error) { if (Current(epoch)) surface.Notice(error.Message); return; }
        finally
        {
            Busy = false;
            if (choice != "create" && Current(epoch)) await RenderAsync();
        }
        if (choice == "create") await EditInstructionAsync(epoch, null);
    }
}
