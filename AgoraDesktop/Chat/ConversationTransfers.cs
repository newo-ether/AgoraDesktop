using System.Diagnostics;
using Agora.Execution;
using Agora.Storage;
using Avalonia.VisualTree;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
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

internal sealed class ConversationTransfers(
    PageDialogs dialogs, Func<double> clientHeight, Func<IClipboard?> clipboard, Func<IStorageProvider> storage, Func<bool> reduced, Action<string> Notice,
    Func<string, string?, Task<StoredConversation>> forkConversation, Func<string, string?, string> shareConversation,
    Func<StoredConversation, Task> openCreated)
{
    internal async Task ForkAsync(string source, string? messageId = null)
    {
        var dialog = new MaterialPageDialog(messageId is null ? UiText.Get("Fork Conversation?") : UiText.Get("Fork From Here?"), reduced());
        var body = new TextBlock { Text = UiText.Get("Create a copy of this conversation. The current conversation stays unchanged."), FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(body);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelFork");
        var fork = MaterialControls.DialogAction("Fork", "ConfirmFork");
        Agora.Storage.StoredConversation? created = null;
        cancel.Click += (_, _) => dialog.Dismiss();
        fork.Click += async (_, _) =>
        {
            if (dialogs.Submitting) return;
            dialogs.Submitting = true; dialog.CanDismiss = false; cancel.IsEnabled = fork.IsEnabled = false;
            fork.Content = new MaterialCircularProgress(20, 3, reduced());
            ((MaterialCircularProgress)fork.Content).Bind(MaterialCircularProgress.ForegroundProperty, dialog.GetResourceObservable("Primary"));
            try
            {
                created = await forkConversation(source, messageId);
                dialog.CanDismiss = true; dialog.Dismiss("forked");
            }
            catch (Exception error)
            {
                Notice(error.Message); dialog.CanDismiss = true; cancel.IsEnabled = fork.IsEnabled = true;
                fork.Content = new TextBlock { Text = UiText.Get("Fork"), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium, LetterSpacing = .1 };
            }
            finally { dialogs.Submitting = false; }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(fork); dialog.Section.Children.Add(dialog.Footer);
        await dialogs.OpenAsync(dialog, cancel);
        if (created is not null) await openCreated(created);
    }

    internal async Task ShareAsync(string source, string? messageId = null)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Share"), reduced());
        var output = new MaterialPlainTextField { Name = "ShareOutput", IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20, Padding = new Thickness(2),
            VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 240, MaxHeight = clientHeight() * .5, Margin = new Thickness(0, 12, 0, 0), Background = Brushes.Transparent };
        var loading = new MaterialCircularProgress(24, 3, reduced()) { HorizontalAlignment = HorizontalAlignment.Left };
        loading.Bind(MaterialCircularProgress.ForegroundProperty, dialog.GetResourceObservable("Primary"));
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
            try { var target = clipboard() ?? throw new InvalidOperationException(); await target.SetTextAsync(output.Text ?? ""); Notice(UiText.Get("Copied")); }
            catch (Exception) { Notice(UiText.Get("Copy failed")); }
        };
        download.Click += async (_, _) =>
        {
            try
            {
                var file = await storage().SaveFilePickerAsync(new FilePickerSaveOptions { Title = UiText.Get("Share"), SuggestedFileName = "conversation.md", DefaultExtension = "md",
                    FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown"] }] });
                if (file is null) return;
                await using var stream = await file.OpenWriteAsync(); stream.SetLength(0);
                await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)); await writer.WriteAsync(output.Text);
            }
            catch (Exception error) { Notice(UiText.Detail(UiText.Get("Download Failed"), error.GetType().Name)); }
        };
        dialog.Footer.Children.Add(close); dialog.Footer.Children.Add(copy); dialog.Footer.Children.Add(download); dialog.Section.Children.Add(dialog.Footer);
        var completion = dialogs.OpenAsync(dialog, close);
        try
        {
            string text = await Task.Run(() => shareConversation(source, messageId));
            if (ReferenceEquals(dialogs.Current, dialog))
            { output.Text = text; content.Children.Clear(); content.Children.Add(output); copy.IsVisible = download.IsVisible = true; }
        }
        catch (Exception error) { Notice(error.Message); dialog.Dismiss(); }
        await completion;
    }
}
