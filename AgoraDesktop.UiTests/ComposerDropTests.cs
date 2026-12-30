using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SkiaSharp;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ComposerDropTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task ComposerDropAsync(DesktopRuntime runtime)
    {
        var chat = Find<Grid>("Chat");
        var input = Find<TextBox>("DraftInput");
        Check(DragDrop.GetAllowDrop(chat), "chat accepts file drops");
        DragEventArgs Drag(RoutedEvent<DragEventArgs> action, IDataTransfer data, DragDropEffects effects)
        {
            var e = new DragEventArgs(action, data, input, new Point(2, 2), KeyModifiers.None) { DragEffects = effects };
            input.RaiseEvent(e);
            return e;
        }

        using var text = new DataTransfer();
        text.Add(DataTransferItem.CreateText("not a file"));
        Check(!Drag(DragDrop.DropEvent, text, DragDropEffects.Copy).Handled, "text drag does not create a file");
        var png = Path.Combine(runtime.Paths.Root, "fixture image.png");
        var txt = Path.Combine(runtime.Paths.Root, "fixture.txt");
        using var bitmap = new SKBitmap(10, 10);
        bitmap.Erase(SKColors.Blue);
        using var bytes = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        await File.WriteAllBytesAsync(png, bytes.ToArray());
        await File.WriteAllTextAsync(txt, "fixture");
        using var data = new DataTransfer();
        using var image = new Avalonia.Media.Imaging.Bitmap(png);
        data.Add(DataTransferItem.Create(DataFormat.Bitmap, image));
        foreach (var path in new[] { png, txt })
            data.Add(DataTransferItem.CreateFile(await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path))
                ?? throw new IOException("Missing local fixture")));
        Check(Drag(DragDrop.DragOverEvent, data, DragDropEffects.Move).DragEffects == DragDropEffects.None,
            "never move a dragged original");
        var drop = Drag(DragDrop.DropEvent, data, DragDropEffects.Move | DragDropEffects.Copy);
        Check(drop.Handled && drop.DragEffects == DragDropEffects.Copy, "mixed drop requests copy");
        var strip = Find<StackPanel>("ComposerAttachmentStrip");
        await UntilAsync(() => runtime.ReadComposerDraft("new-chat").Attachments is
            [{ Type: "image", State: "ready" }, { Type: "file", State: "ready" }] &&
            strip.Children.Count == 2 && strip.Children[1].Bounds.Height > 0, "mixed drop preserves types and order");
        await UntilAsync(() => strip.Children[0] is ComposerAttachmentTile { Presentation: "media-success" } &&
            strip.Children[0].GetVisualDescendants().OfType<Button>().Any(b => b.Name == "PreviewComposerAttachment" && b.IsEnabled) &&
            !strip.Children[0].GetVisualDescendants().OfType<TextBlock>().Any(b => b.Name == "ComposerAttachmentName" && b.IsVisible),
            "Image preview is clickable with no filename");
        foreach (var tile in strip.Children)
        {
            var remove = tile.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveComposerAttachment");
            var icon = (MaterialIcon)remove.Content!;
            var center = icon.TranslatePoint(new Point(icon.Bounds.Width / 2, icon.Bounds.Height / 2), remove)!.Value;
            Check(Math.Abs(remove.Bounds.Width - 18) <= 1 && remove.Bounds.Width == remove.Bounds.Height &&
                remove.CornerRadius == new CornerRadius(9) && Math.Abs(icon.Bounds.Width - 10) <= 1 &&
                Math.Abs(center.X - remove.Bounds.Width / 2) < 1 && Math.Abs(center.Y - remove.Bounds.Height / 2) < 1,
                $"round remove button with centered icon {remove.Bounds}, {icon.Bounds}, {center}");
        }
        Click("RemoveComposerAttachment");
        await UntilAsync(() => strip.Children.Count == 1, "remove just the first attachment");
        Click("RemoveComposerAttachment");
        await UntilAsync(() => strip.Children.Count == 0, "remove last attachment");
        using var bitmapOnly = new DataTransfer();
        bitmapOnly.Add(DataTransferItem.Create(DataFormat.Bitmap, image));
        Drag(DragDrop.DropEvent, bitmapOnly, DragDropEffects.Copy);
        await UntilAsync(() => runtime.ReadComposerDraft("new-chat").Attachments is
            [{ Type: "image", State: "ready", FileName: "Image.png" }] && strip.Children.Count == 1,
            "a bitmap without a path becomes a single PNG");
        var retired = strip.Children[0];
        var staleRemove = retired.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveComposerAttachment");
        var before = runtime.ReadComposerDraft("new-chat");
        window.StartNewChat();
        await UntilAsync(() => strip.Children.Count == 1 && strip.Children[0] != retired &&
            strip.Children[0].Bounds.Height > 0, "new-chat remount owns new attachment actions");
        staleRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(runtime.ReadComposerDraft("new-chat").Revision == before.Revision,
            "retired remove cannot mutate the same draft after remount");
        Click("RemoveComposerAttachment");
        await UntilAsync(() => strip.Children.Count == 0, "remove bitmap");
        Check(File.Exists(png) && File.Exists(txt) && provider.Requests == 0,
            "drag and remove leave originals in place without sending");
    }
}
