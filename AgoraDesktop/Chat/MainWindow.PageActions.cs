using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _pageActionBusy;
    private const string ForkGeometry = "M14 4l2.29 2.29-2.88 2.88 1.42 1.42 2.88-2.88L20 10V4zm-4 0H4v6l2.29-2.29 4.71 4.7V20h2v-8.41l-5.29-5.3z";
    private const string ShareGeometry = "M18 16.08 C17.24 16.08 16.56 16.38 16.04 16.85 L8.91 12.7 C8.96 12.47 9 12.24 9 12 C9 11.76 8.96 11.53 8.91 11.3 L15.96 7.19 C16.5 7.69 17.21 8 18 8 C19.66 8 21 6.66 21 5 C21 3.34 19.66 2 18 2 C16.34 2 15 3.34 15 5 C15 5.24 15.04 5.47 15.09 5.7 L8.04 9.81 C7.5 9.31 6.79 9 6 9 C4.34 9 3 10.34 3 12 C3 13.66 4.34 15 6 15 C6.79 15 7.5 14.69 8.04 14.19 L15.16 18.35 C15.11 18.56 15.08 18.78 15.08 19 C15.08 20.61 16.39 21.92 18 21.92 C19.61 21.92 20.92 20.61 20.92 19 C20.92 17.39 19.61 16.08 18 16.08 z";
    private const string PromptGeometry = RoundedIcons.Psychology;

    private void OpenPageActions()
    {
        bool ready = _graph is not null && !ConversationSwitching && !_pageActionBusy && !IsSubmitting(_conversationId);
        bool enabled = ready && !_graph!.Runs.Any(run => run.IsLive);
        var current = _graph?.Conversation;
        OpenMessageMenu(MoreButton,
        [
            new("ThreadSearchMenu", UiText.Get("Search"), "M15.5 14h-.79l-.28-.27A6.5 6.5 0 1 0 13.73 14.43l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z", OpenThreadSearch, ready),
            new("SystemPromptMenu", UiText.Get("System Prompt"), PromptGeometry, async () => await PickSystemPromptAsync(), !ConversationSwitching && !_pageActionBusy),
            .. SyncMenuEntries(current, !ConversationSwitching && !_pageActionBusy && !ComposerLocked),
            new("ForkConversationMenu", UiText.Get("Fork Conversation"), ForkGeometry, async () => await ForkConversationDialogAsync(), enabled),
            new("ShareConversationMenu", UiText.Get("Share"), ShareGeometry, async () => await ShareConversationDialogAsync(), enabled),
            new("RenameChatMenu", UiText.Get("Rename"), EditGeometry, async () => await RenameConversationAsync(current!), ready),
            new("DeleteChatMenu", ChatDeleteLabel(current?.Id), DeleteGeometry, async () => await DeleteConversationAsync(current!), enabled, true)
        ]);
    }

    private async Task ForkConversationDialogAsync(string? messageId = null)
    {
        string source = _conversationId;
        var dialog = new MaterialPageDialog(messageId is null ? UiText.Get("Fork Conversation?") : UiText.Get("Fork From Here?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Create a copy of this conversation. The current conversation stays unchanged."), FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(body);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelFork");
        var fork = MaterialControls.DialogAction("Fork", "ConfirmFork");
        Agora.Storage.StoredConversation? created = null;
        cancel.Click += (_, _) => dialog.Dismiss();
        fork.Click += async (_, _) =>
        {
            if (_pageActionBusy) return;
            _pageActionBusy = true; dialog.CanDismiss = false; cancel.IsEnabled = fork.IsEnabled = false;
            fork.Content = new MaterialCircularProgress(20, 3, ReducedMotion);
            ((MaterialCircularProgress)fork.Content).Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
            try
            {
                created = await _runtime.Branches.ForkAsync(source, messageId);
                dialog.CanDismiss = true; dialog.Dismiss("forked");
            }
            catch (Exception error)
            {
                Notice(error.Message); dialog.CanDismiss = true; cancel.IsEnabled = fork.IsEnabled = true;
                fork.Content = new TextBlock { Text = UiText.Get("Fork"), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium, LetterSpacing = .1 };
            }
            finally { _pageActionBusy = false; }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(fork); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
        if (created is not null) { await ReloadAsync(); SelectConversation(created); }
    }

    private async Task ShareConversationDialogAsync(string? messageId = null)
    {
        string source = _conversationId;
        var dialog = new MaterialPageDialog(UiText.Get("Share"), ReducedMotion);
        var output = new MaterialPlainTextField { Name = "ShareOutput", IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20, Padding = new Thickness(2),
            VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 240, MaxHeight = ClientSize.Height * .5, Margin = new Thickness(0, 12, 0, 0), Background = Brushes.Transparent };
        var loading = new MaterialCircularProgress(24, 3, ReducedMotion) { HorizontalAlignment = HorizontalAlignment.Left };
        loading.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        // The browser textarea is inline-level and retains its 7px baseline descent below the box.
        var content = new Grid { Margin = new Thickness(0, 0, 0, 7) }; content.Children.Add(loading);
        dialog.Section.Children.Add(content);
        var close = MaterialControls.DialogAction("Close", "CloseShare");
        var copy = MaterialControls.DialogAction("Copy", "CopyShare");
        var download = MaterialControls.DialogAction("Download", "DownloadShare");
        copy.IsVisible = download.IsVisible = false;
        close.Click += (_, _) => dialog.Dismiss();
        copy.Click += async (_, _) =>
        {
            try { if (Clipboard is null) throw new InvalidOperationException(); await Clipboard.SetTextAsync(output.Text ?? ""); Notice(UiText.Get("Copied")); }
            catch (Exception) { Notice(UiText.Get("Copy failed")); }
        };
        download.Click += async (_, _) =>
        {
            try
            {
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = UiText.Get("Share"), SuggestedFileName = "conversation.md", DefaultExtension = "md",
                    FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown"] }] });
                if (file is null) return;
                await using var stream = await file.OpenWriteAsync(); stream.SetLength(0);
                await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)); await writer.WriteAsync(output.Text);
            }
            catch (Exception error) { Notice(UiText.Detail(UiText.Get("Download Failed"), error.GetType().Name)); }
        };
        dialog.Footer.Children.Add(close); dialog.Footer.Children.Add(copy); dialog.Footer.Children.Add(download); dialog.Section.Children.Add(dialog.Footer);
        var completion = OpenPageDialogAsync(dialog, close);
        try
        {
            string text = await Task.Run(() => _runtime.ShareConversation(source, messageId));
            if (ReferenceEquals(_pageDialog, dialog))
            { output.Text = text; content.Children.Clear(); content.Children.Add(output); copy.IsVisible = download.IsVisible = true; }
        }
        catch (Exception error) { Notice(error.Message); dialog.Dismiss(); }
        await completion;
    }
}
