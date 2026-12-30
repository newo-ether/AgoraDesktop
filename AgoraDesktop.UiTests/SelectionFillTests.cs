using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class SelectionFillTests
{
    // Every full-row choice in a dialog or the Ask User bar must take the
    // content width, so the ripple and hit area span the whole row.
    public static async Task CheckSelectionFillAsync()
    {
        var dialog = new MaterialPageDialog("Selection fill", false);
        var host = new Window { Content = dialog, Width = 520, Height = 440, ShowInTaskbar = false };
        host.Show();
        try
        {
            var promptOptions = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string title in new[] { "Global Default", "Short", "A longer system prompt title" })
            {
                var prompt = new MaterialRadioButton { GroupName = "selection-fill-prompt", Classes = { "promptChoice" },
                    HorizontalAlignment = HorizontalAlignment.Stretch, Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap } };
                promptOptions.Children.Add(prompt);
            }
            var viewport = new ScrollViewer { Content = promptOptions, MaxHeight = 220,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            dialog.Section.Children.Add(viewport);

            var askOptions = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string label in new[] { "First option", "Second option with a much longer label" })
            {
                var choice = new MaterialCheckBox { HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
                askOptions.Children.Add(choice);
            }
            dialog.Section.Children.Add(askOptions);

            // A plain Button shares the feedback template with toggles. Binding
            // TouchFeedback to only one family drops the other's ripple.
            var plainButton = new Button { Content = "Plain action", HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 48, Foreground = new SolidColorBrush(Color.FromRgb(140, 220, 150)) };
            dialog.Section.Children.Add(plainButton);

            var cancel = MaterialControls.DialogAction("Cancel", "SelectionFillCancel");
            var ok = MaterialControls.DialogAction("OK", "SelectionFillOk");
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(ok);
            dialog.Section.Children.Add(dialog.Footer);

            await Task.Delay(450);
            host.UpdateLayout();
            await Task.Delay(60);
            host.UpdateLayout();
            double contentWidth = dialog.Section.Bounds.Width;
            Check(contentWidth > 300, $"dialog content width is usable ({contentWidth})");
            foreach (var option in dialog.Section.GetVisualDescendants()
                         .OfType<ToggleButton>()
                         .Where(item => item is MaterialRadioButton or MaterialCheckBox && item.Bounds.Width > 0))
            {
                Check(Math.Abs(option.Bounds.Width - contentWidth) < 2,
                    $"{option.GetType().Name} fills content width ({option.Bounds.Width} vs {contentWidth})");
                Check(option.GetVisualDescendants().OfType<TouchFeedback>().Any(),
                    $"{option.GetType().Name} carries a ripple layer");
            }

            string directory = Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is { Length: > 0 } dir
                ? dir : Path.Combine(Path.GetTempPath(), "AgoraDesktop-selection-fill");
            Directory.CreateDirectory(directory);
            using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(host.Bounds.Size, 1));
            snapshot.Render(host);
            string path = Path.Combine(directory, "selection-fill.png");
            snapshot.Save(path, PngBitmapEncoderOptions.Default);
            Console.WriteLine($"Selection fill screenshot: {path}");

            // A resting render never shows a ripple. Press the first prompt
            // option and capture mid-press, while its wave is still held.
            var firstOption = (ToggleButton)promptOptions.Children[0];
            var pointer = new Pointer(78, PointerType.Mouse, true);
            var pressPoint = firstOption.TranslatePoint(
                new Point(96, firstOption.Bounds.Height / 2), host)!.Value;
            firstOption.RaiseEvent(new PointerPressedEventArgs(firstOption, pointer, host, pressPoint, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            var firstFeedback = firstOption.GetVisualDescendants().OfType<TouchFeedback>().Single();
            // Capture while the wave is still small, so the screenshot shows a
            // growing circle around the press point instead of a full-row wash.
            for (int i = 0; i < 30 && !(firstFeedback.WaveProgress > 0.05 && firstFeedback.WaveProgress < 0.35); i++)
                await Task.Delay(20);
            host.UpdateLayout();
            Check(firstFeedback.WaveProgress > 0.05,
                $"pressed option shows a ripple wave (progress {firstFeedback.WaveProgress})");
            using var pressedSnapshot = new RenderTargetBitmap(PixelSize.FromSize(host.Bounds.Size, 1));
            pressedSnapshot.Render(host);
            string pressedPath = Path.Combine(directory, "selection-fill-pressed.png");
            pressedSnapshot.Save(pressedPath, PngBitmapEncoderOptions.Default);
            Console.WriteLine($"Selection fill pressed screenshot: {pressedPath}");
            firstOption.RaiseEvent(new PointerReleasedEventArgs(firstOption, pointer, host, pressPoint, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));

            // The same press on a plain Button must also start a wave.
            var buttonPointer = new Pointer(79, PointerType.Mouse, true);
            var buttonPoint = plainButton.TranslatePoint(
                new Point(80, plainButton.Bounds.Height / 2), host)!.Value;
            plainButton.RaiseEvent(new PointerPressedEventArgs(plainButton, buttonPointer, host, buttonPoint, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            var buttonFeedback = plainButton.GetVisualDescendants().OfType<TouchFeedback>().Single();
            for (int i = 0; i < 30 && !(buttonFeedback.WaveProgress > 0.05 && buttonFeedback.WaveProgress < 0.35); i++)
                await Task.Delay(20);
            host.UpdateLayout();
            Check(buttonFeedback.WaveProgress > 0.05,
                $"pressed plain button shows a ripple wave (progress {buttonFeedback.WaveProgress})");
            using var buttonSnapshot = new RenderTargetBitmap(PixelSize.FromSize(host.Bounds.Size, 1));
            buttonSnapshot.Render(host);
            string buttonPath = Path.Combine(directory, "selection-fill-button-pressed.png");
            buttonSnapshot.Save(buttonPath, PngBitmapEncoderOptions.Default);
            Console.WriteLine($"Selection fill plain button pressed screenshot: {buttonPath}");
            plainButton.RaiseEvent(new PointerReleasedEventArgs(plainButton, buttonPointer, host, buttonPoint, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
        }
        finally { host.Close(); }
    }
}
