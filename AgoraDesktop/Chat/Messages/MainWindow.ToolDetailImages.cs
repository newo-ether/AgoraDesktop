using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed partial class ToolDetailPanel
    {
        private Control? ToolImages(JsonElement detail, JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Array || !Values(detail, "images").Any()) return null;
            string root = System.IO.Path.Combine(_window._runtime.Paths.Root, "media");
            string label = TextOf(detail, "imageLabel"), failure = TextOf(detail, "imageFailedLabel");
            bool square = Flag(detail, "squareCrop");
            var loaded = new SortedDictionary<int, MessageAttachment>();
            var images = new StackPanel { Name = "ToolDetailImages", Spacing = 10, Margin = new Thickness(0, 0, 0, 12) };
            foreach (var image in Values(detail, "images"))
            {
                int index = Field(image, "index").GetInt32();
                if (index < 0 || index >= source.GetArrayLength()) continue;
                string path = Flag(image, "unavailable") ? "" : TextOf(source[index], "path");
                double Ratio()
                {
                    var w = Field(image, "width");
                    var h = Field(image, "height");
                    return w.ValueKind == JsonValueKind.Number && h.ValueKind == JsonValueKind.Number &&
                        w.GetDouble() > 0 && h.GetDouble() > 0 ? Math.Clamp(w.GetDouble() / h.GetDouble(), .55, 2.2) : 1;
                }
                var button = new MaterialButton
                {
                    Name = "ToolImage", Padding = default, MinHeight = 0, MinWidth = 0, CornerRadius = new CornerRadius(12),
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch, ClipToBounds = true, IsHitTestVisible = false, Focusable = false
                };
                AutomationProperties.SetName(button, label);
                var frame = new Border { ClipToBounds = true, CornerRadius = new CornerRadius(12) };
                frame.Bind(BackgroundProperty, frame.GetResourceObservable("SurfaceHighest"));
                button.Content = frame;
                button.Click += async (_, e) =>
                {
                    e.Handled = true;
                    if (!loaded.ContainsKey(index)) return;
                    int selected = loaded.Keys.TakeWhile(i => i < index).Count();
                    await _window.OpenAttachmentViewerAsync(loaded.Values.ToArray(), selected, root, _window._pageDialog);
                };
                // Keep the aspect-ratio box through load and failure. The decoder uses
                // OpenOwned for containment checks and discards stale async completions.
                var host = new ToolImageBox(square, Ratio()) { Child = button };
                host.EffectiveViewportChanged += (_, e) =>
                {
                    var view = e.EffectiveViewport;
                    if (view.Width <= 0 || view.Bottom < -400 || view.Top > host.Bounds.Height + 400)
                    {
                        frame.Child = null;
                        button.Focusable = button.IsHitTestVisible = false;
                        return;
                    }
                    if (frame.Child != null) return;
                    var preview = new AttachmentPreviewImage(path, root, false, _window.ReducedMotion,
                        toolPreview: true, squareCrop: square);
                    preview.Completed += success =>
                    {
                        if (success) loaded[index] = new MessageAttachment(path, label, "image", false);
                        else loaded.Remove(index);
                        AutomationProperties.SetName(button, success ? label : failure);
                        button.Focusable = button.IsHitTestVisible = success;
                    };
                    frame.Child = preview;
                };
                images.Children.Add(host);
            }
            return images.Children.Count == 0 ? null : images;
        }

        private sealed class ToolImageBox(bool square, double ratio) : Decorator
        {
            protected override Size MeasureOverride(Size availableSize)
            {
                double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 420;
                var size = new Size(width, square ? width : Math.Clamp(width / ratio, 140, 420));
                Child?.Measure(size);
                return size;
            }
        }
    }
}
