using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task PickSystemPromptAsync()
    {
        string conversation = _conversationId;
        var prompts = _runtime.ReadSystemPrompts();
        string? selected = _runtime.ReadConversationSystemPromptId(conversation);
        var settings = _runtime.Settings.Read().Element;
        string? active = settings.TryGetProperty("activeSystemPromptId", out var value) ? value.GetString() : null;
        var dialog = new WebPageDialog("System Prompt", ReducedMotion);
        var options = new StackPanel { Name = "PromptOptions" };
        var viewport = new ScrollViewer { Content = options, MaxHeight = ClientSize.Height * .5,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        void Add(string? id, string title)
        {
            var choice = new MaterialRadioButton { Name = id is null ? "GlobalPromptOption" : null, GroupName = "conversation-system-prompt",
                Classes = { "promptChoice" }, IsChecked = selected == id,
                Content = new TextBlock { Text = title, FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(choice, title);
            choice.IsCheckedChanged += (_, _) => { if (choice.IsChecked == true) selected = id; };
            options.Children.Add(choice);
        }
        Add(null, "Global Default (" + (prompts.FirstOrDefault(item => item.Id == active)?.Title ?? "No system prompt") + ")");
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
                await _runtime.SetConversationSystemPromptAsync(conversation, selected);
                dialog.CanDismiss = true; dialog.Dismiss("saved");
            }
            catch (Exception error) { Notice(error.Message); dialog.CanDismiss = true; save.IsEnabled = cancel.IsEnabled = true; }
            finally { _pageActionBusy = false; }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, options.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true) ?? options.Children[0]);
        RefreshContextUsage();
    }
}
