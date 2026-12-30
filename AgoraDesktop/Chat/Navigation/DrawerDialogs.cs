using System;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class DrawerDialogs(
    DrawerView view, PageDialogs dialogs, PageMenus menus, Func<PeerConversationActions> peers,
    DrawerCommands commands, DrawerTitles titles, (string Edit, string Delete) icons, Func<Func<Task>, Task> cover)
{
    internal DrawerTitles Titles => titles;
    internal DrawerCommands Commands => commands;

    internal void OpenMenu(StoredConversation conversation, Control anchor)
    {
        var page = view.Page;
        bool enabled = !page.Transitioning && !commands.Submitting(conversation.Id);
        menus.Open(anchor,
        [
            new("PinConversation", DrawerCommands.IsPinned(conversation) ? UiText.Get("Unpin") : UiText.Get("Pin"), "M16 9V4h1V2H7v2h1v5l-2 2v2h5v9h2v-9h5v-2z",
                async () => await commands.ToggleAsync(conversation), enabled),
            new("GenerateConversationTitle", UiText.Get("Generate Title"), "M17.65 6.35A7.95 7.95 0 0 0 12 4a8 8 0 1 0 7.93 9h-2.02A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4z",
                async () => await titles.GenerateTitleAsync(conversation.Id), enabled),
            .. peers().SyncMenuEntries(conversation, enabled, drawer: true),
            new("RenameConversation", UiText.Get("Rename"), icons.Edit, async () => await RenameConversationAsync(conversation), enabled),
            new("DeleteConversation", peers().ChatDeleteLabel(conversation.Id), icons.Delete, async () => await DeleteConversationAsync(conversation), enabled && !page.Catalog.Generating.Contains(conversation.Id), true)
        ]);
    }

    internal async Task RenameConversationAsync(StoredConversation conversation)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Rename Chat"), view.Page.Reduced);
        var field = new MaterialTextField { Name = "ConversationRenameText", Text = conversation.Title, Height = 49, MinHeight = 0, Padding = new Thickness(16, 12), FontSize = 16, LineHeight = 23 };
        bool edited = false;
        field.TextChanging += (_, _) => edited = true;
        dialog.Section.Children.Add(field);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelConversationRename");
        var save = MaterialControls.DialogAction("Save", "SaveConversationRename");
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => dialog.Dismiss(edited ? field.Text ?? "" : null);
        field.AddHandler(TextBox.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { dialog.Dismiss(edited ? field.Text ?? "" : null); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        if (await dialogs.OpenAsync(dialog, field) is { } title)
            await commands.RenameAsync(conversation, title);
    }

    internal async Task DeleteConversationAsync(StoredConversation conversation)
    {
        if (await peers().TryTrashSharedChatAsync(conversation.Id)) return;
        var dialog = new MaterialPageDialog(UiText.Get("Delete Chat?"), view.Page.Reduced);
        var body = new TextBlock { Text = UiText.Get("Are you sure you want to delete this conversation? This action cannot be undone."), FontSize = 13,
            LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap, FontFamily = view.Host.FontFamily };
        body.Measure(new Size(512, double.PositiveInfinity));
        dialog.PreferredWidth = Math.Clamp(Math.Ceiling(body.DesiredSize.Width) + 48, 480, 560);
        body.Bind(TextBlock.ForegroundProperty, view.Host.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19, IsVisible = false, Margin = new Thickness(0, 16, 0, 0) };
        failure.Bind(TextBlock.ForegroundProperty, view.Host.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelConversationDelete");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmConversationDelete");
        confirm.Bind(Button.ForegroundProperty, view.Host.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            confirm.Content = new MaterialCircularProgress(20, 3, view.Page.Reduced) { Foreground = confirm.Foreground };
            try
            {
                if (peers().IsSharedChat(conversation.Id)) throw new InvalidOperationException();
                await commands.DeleteAndRefreshAsync(conversation, () =>
                {
                    dialog.CanDismiss = true;
                    dialog.Dismiss();
                }, cover);
            }
            catch (Exception error)
            {
                failure.IsVisible = true;
                Avalonia.Automation.AutomationProperties.SetHelpText(failure, error.Message);
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                dialog.CanDismiss = true; cancel.IsEnabled = confirm.IsEnabled = true;
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await dialogs.OpenAsync(dialog, cancel);
    }
}
