using System;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.IO;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AgoraDesktop;

internal sealed class HtmlPreviewActions(Control shell, PageDialogs dialogs, string shareGeometry,
    Func<bool> reduceMotion, Action<string> Notice, Action<Control, MaterialMenuItem[]> OpenMessageMenu)
{
    internal void OpenMenu(Control anchor, Action? reload, string value)
    {
        var share = new MaterialMenuItem("HtmlShare", UiText.Get("Share HTML"), shareGeometry, async () =>
        {
            var dialog = new MaterialPageDialog(UiText.Get("Share HTML"), reduceMotion());
            var source = new MaterialPlainTextField { IsReadOnly = true, AcceptsReturn = true, Text = value, MaxHeight = 320 };
            var close = MaterialControls.DialogAction("Close", "CloseHtmlShare");
            var copy = MaterialControls.DialogAction("Copy", "CopyHtmlShare");
            copy.Click += async (_, _) =>
            {
                try
                {
                    await CopyHtmlFileAsync(value);
                    Notice(UiText.Get("Copied"));
                }
                catch (Exception) { Notice(UiText.Get("Copy failed")); }
            };
            dialog.Section.Children.Add(source);
            dialog.Footer.Children.Add(close);
            dialog.Footer.Children.Add(copy);
            dialog.Section.Children.Add(dialog.Footer);
            close.Click += (_, _) => dialog.Dismiss();
            await dialogs.OpenAsync(dialog, close);
        });
        if (reload == null) OpenMessageMenu(anchor, [share]);
        else OpenMessageMenu(anchor, [new("HtmlReload", UiText.Get("Reload"), RoundedIcons.Refresh, reload), share]);
    }

    internal async Task CopyHtmlFileAsync(string value)
    {
        if (TopLevel.GetTopLevel(shell) is not Window owner || owner.Clipboard is not { } clipboard) throw new InvalidOperationException();
        var folder = Directory.CreateTempSubdirectory("Agora-HTML-");
        string path = Path.Combine(folder.FullName, "preview.html");
        try
        {
            await File.WriteAllTextAsync(path, value);
            var file = await owner.StorageProvider.TryGetFileFromPathAsync(new Uri(path)) ?? throw new IOException();
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            await clipboard.SetDataAsync(transfer);
            _ = ReleaseHtmlFileAsync(owner, path, folder, clipboard, transfer);
        }
        catch { RemoveHtmlFile(path, folder); throw; }
    }

    private static async Task ReleaseHtmlFileAsync(Window owner, string path, DirectoryInfo folder, IClipboard clipboard, IAsyncDataTransfer transfer)
    {
        void Cleanup(object? sender, EventArgs e) => RemoveHtmlFile(path, folder);
        owner.Closed += Cleanup;
        try
        {
            // Compare only the object we own. Never fetch another application's clipboard.
            while (owner.IsVisible)
            {
                await Task.Delay(1000);
                if (!ReferenceEquals(transfer, await clipboard.TryGetInProcessDataAsync())) break;
            }
        }
        catch (Exception error)
        {
            // Clipboard may become unavailable at log-out. Never log its contents.
            System.Diagnostics.Debug.WriteLine("HTML clipboard lifetime: " + error.GetType().Name);
        }
        finally
        {
            owner.Closed -= Cleanup;
            RemoveHtmlFile(path, folder);
        }
    }

    private static void RemoveHtmlFile(string path, DirectoryInfo folder)
    {
        try { File.Delete(path); folder.Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine("HTML preview cleanup: " + e.GetType().Name);
        }
    }
}
