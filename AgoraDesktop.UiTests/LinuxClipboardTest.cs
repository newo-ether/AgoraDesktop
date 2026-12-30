using Avalonia.Input;
using Avalonia.Input.Platform;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class LinuxClipboardTest
{
    // Runs only on a private Xvfb display. Never replace the operator's clipboard.
    internal static async Task CheckPrivateClipboardAsync(MainWindow window)
    {
        var clipboard = window.Clipboard ?? throw new InvalidOperationException();
        const string html = "<main>Hello, 你好</main>";
        await window.CopyHtmlFileAsync(html);
        var copy = await clipboard.TryGetInProcessDataAsync() ?? throw new InvalidOperationException("No in-process clipboard.");
        var file = await copy.TryGetFileAsync() ?? throw new InvalidOperationException("HTML paste lost its file.");
        string path = file.Path.LocalPath;
        await Task.Delay(1200);
        Check(File.ReadAllText(path) == html, "HTML clipboard keeps the owned file intact");
        await clipboard.SetTextAsync("replacement");
        for (int i = 0; i < 40 && File.Exists(path); i++) await Task.Delay(100);
        Check(!File.Exists(path) && !Directory.Exists(Path.GetDirectoryName(path)), "clipboard change releases only its staging folder");
    }
}
