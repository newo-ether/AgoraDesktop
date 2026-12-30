using Agora.Execution;
using static AgoraDesktop.UiText;
using Avalonia.Automation;
using Avalonia.Layout;
using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private MaterialPageDialog? _pageDialog;

    private async Task<string?> OpenPageDialogAsync(MaterialPageDialog dialog, Control? initialFocus = null)
    {
        if (_pageDialog is not null) return null;
        var restore = FocusManager?.GetFocusedElement();
        _pageDialog = dialog;
        UpdateOverlayInput();
        dialog.ZIndex = 20;
        Grid.SetRow(dialog, 1);
        Shell.Children.Add(dialog);
        dialog.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_pageDialog, dialog)) (initialFocus ?? dialog.Footer.Children.FirstOrDefault() ?? dialog).Focus();
        }, DispatcherPriority.Loaded);
        try { return await dialog.Completion; }
        finally
        {
            Shell.Children.Remove(dialog);
            _pageDialog = null;
            UpdateOverlayInput();
            restore?.Focus();
            Dispatcher.UIThread.Post(TryOpenMediaEditor, DispatcherPriority.Background);
        }
    }

    private async Task<bool> ConfirmDestructiveActionAsync(string title, string message, string action, string cancelText,
        Func<MaterialPageDialog, Control, Task<string?>>? present = null)
    {
        var question = SettingsConfirmation.Destructive(ReducedMotion, title, message, action, cancelText);
        return await question.ShowAsync(present ?? OpenPageDialogAsync);
    }

    private async Task SystemPromptSelectorAsync(string? selected, Func<string?, Task> apply)
    {
        while (!_windowClosed)
        {
            if (await ChoosePromptAsync() != "create") return;
            var editorDialog = new MaterialPageDialog(Get("Add System Prompt"), ReducedMotion) { PreferredWidth = 840 };
            var draft = DesktopRuntime.CreateSystemPromptDraft(builtIn: true, language: UiText.Language);
            var data = System.Text.Json.Nodes.JsonNode.Parse(draft.Json)!.AsObject();
            data["title"] = "";
            data["id"] = Guid.NewGuid().ToString();
            var editor = new DesktopPromptEditor(new(data.ToJsonString()), false, ReducedMotion,
                () => editorDialog.Dismiss(), definition =>
                {
                    try
                    {
                        _runtime.SaveSystemPromptDefinition(definition);
                        selected = definition.Element.GetProperty("id").GetString();
                        editorDialog.Dismiss();
                        return null;
                    }
                    catch (Exception error) { return error.Message; }
                }, (anchor, actions) => OpenMessageMenu(anchor, actions));
            editorDialog.Surface.Child = editor.Page;
            await OpenPageDialogAsync(editorDialog, editor.Page);
        }

        async Task<string?> ChoosePromptAsync()
        {
            var prompts = _runtime.ReadSystemPrompts();
            var settings = _runtime.Settings.Read().Element;
            string? active = settings.TryGetProperty("activeSystemPromptId", out var value) ? value.GetString() : null;
            var dialog = new MaterialPageDialog(Get("System Prompt"), ReducedMotion);
            var options = new StackPanel { Name = "PromptOptions", HorizontalAlignment = HorizontalAlignment.Stretch };
            var viewport = new ScrollViewer { Content = options, MaxHeight = ClientSize.Height * .5,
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
            Add(null, Get("Global Default (%1$s)").Replace("%1$s", prompts.FirstOrDefault(item => item.Id == active)?.Title ?? Get("No system prompt")));
            foreach (var item in prompts) Add(item.Id, item.Title);
            dialog.Section.Children.Add(viewport);
            var cancel = MaterialControls.DialogAction("Cancel", "CancelSystemPrompt");
            var save = MaterialControls.DialogAction("Save", "SaveSystemPrompt");
            cancel.Click += (_, _) => dialog.Dismiss();
            save.Click += async (_, _) =>
            {
                if (_pageActionBusy) return;
                _pageActionBusy = true; dialog.CanDismiss = false; save.IsEnabled = cancel.IsEnabled = false;
                try
                {
                    await apply(selected);
                    dialog.CanDismiss = true; dialog.Dismiss("saved");
                }
                catch (Exception error) { Notice(error.Message); dialog.CanDismiss = true; save.IsEnabled = cancel.IsEnabled = true; }
                finally { _pageActionBusy = false; }
            };
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
            var create = MaterialControls.DialogAction("Create", "CreateSystemPrompt");
            create.HorizontalAlignment = HorizontalAlignment.Left;
            create.Margin = new Thickness(0, 24, 0, 0);
            create.Click += (_, _) => dialog.Dismiss("create");
            Grid.SetColumn(dialog.Footer, 1);
            dialog.Section.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), Children = { create, dialog.Footer } });
            return await OpenPageDialogAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true) ?? options.Children[0]);
        }
    }
}
