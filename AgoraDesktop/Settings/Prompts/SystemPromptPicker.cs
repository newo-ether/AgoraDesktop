using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class SystemPromptPicker(
    ISystemPromptCatalog prompts, Func<string?> activePrompt, PageDialogs dialogs, PageMenus menus,
    Func<bool> closed, Func<bool> reduced, Func<double> height, Action<string> notice)
{
    internal async Task SelectAsync(string? selected, Func<string?, Task> apply)
    {
        while (!closed())
        {
            if (await ChoosePromptAsync() != "create") return;
            var editorDialog = new MaterialPageDialog(Get("Add System Prompt"), reduced()) { PreferredWidth = 840 };
            var draft = DesktopRuntime.CreateSystemPromptDraft(builtIn: true, language: UiText.Language);
            var data = System.Text.Json.Nodes.JsonNode.Parse(draft.Json)!.AsObject();
            data["title"] = "";
            data["id"] = Guid.NewGuid().ToString();
            var editor = new DesktopPromptEditor(new(data.ToJsonString()), false, reduced(),
                () => editorDialog.Dismiss(), definition =>
                {
                    try
                    {
                        prompts.SaveSystemPromptDefinition(definition);
                        selected = definition.Element.GetProperty("id").GetString();
                        editorDialog.Dismiss();
                        return null;
                    }
                    catch (Exception error) { return error.Message; }
                }, (anchor, actions) => menus.Open(anchor, actions));
            editorDialog.Surface.Child = editor.Page;
            await dialogs.OpenAsync(editorDialog, editor.Page);
        }

        async Task<string?> ChoosePromptAsync()
        {
            var optionsCatalog = prompts.ReadSystemPrompts();
            var active = activePrompt();
            var dialog = new MaterialPageDialog(Get("System Prompt"), reduced());
            var options = new StackPanel { Name = "PromptOptions", HorizontalAlignment = HorizontalAlignment.Stretch };
            var viewport = new ScrollViewer { Content = options, MaxHeight = height() * .5,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            void Add(string? id, string title)
            {
                var choice = new MaterialRadioButton { Name = id is null ? "GlobalPromptOption" : null, GroupName = "conversation-system-prompt",
                    HorizontalAlignment = HorizontalAlignment.Stretch, Classes = { "promptChoice" }, IsChecked = selected == id,
                    Content = new TextBlock { Text = title, FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap } };
                AutomationProperties.SetName(choice, title);
                choice.IsCheckedChanged += (_, _) => { if (choice.IsChecked == true) selected = id; };
                options.Children.Add(choice);
            }
            Add(null, Get("Global Default (%1$s)").Replace("%1$s", optionsCatalog.FirstOrDefault(item => item.Id == active)?.Title ?? Get("No system prompt")));
            foreach (var item in optionsCatalog) Add(item.Id, item.Title);
            dialog.Section.Children.Add(viewport);
            var cancel = MaterialControls.DialogAction("Cancel", "CancelSystemPrompt");
            var save = MaterialControls.DialogAction("Save", "SaveSystemPrompt");
            cancel.Click += (_, _) => dialog.Dismiss();
            save.Click += async (_, _) =>
            {
                if (dialogs.Submitting) return;
                dialogs.Submitting = true; dialog.CanDismiss = false; save.IsEnabled = cancel.IsEnabled = false;
                try
                {
                    await apply(selected);
                    dialog.CanDismiss = true; dialog.Dismiss("saved");
                }
                catch (Exception error) { notice(error.Message); dialog.CanDismiss = true; save.IsEnabled = cancel.IsEnabled = true; }
                finally { dialogs.Submitting = false; }
            };
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
            var create = MaterialControls.DialogAction("Create", "CreateSystemPrompt");
            create.HorizontalAlignment = HorizontalAlignment.Left;
            create.Margin = new Thickness(0, 24, 0, 0);
            create.Click += (_, _) => dialog.Dismiss("create");
            Grid.SetColumn(dialog.Footer, 1);
            dialog.Section.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), Children = { create, dialog.Footer } });
            return await dialogs.OpenAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true) ?? options.Children[0]);
        }
    }
}
