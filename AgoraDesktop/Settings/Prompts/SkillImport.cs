using System;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

internal static class SkillImport
{
    public static async Task PickAsync(IStorageProvider storage, InstructionFileStore skills, SettingsWrites writes,
        Func<bool> current)
    {
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiText.Get("From Markdown File"), AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown", "text/plain", "application/octet-stream"] }]
        });
        if (files.Count == 0) return;
        using var file = files[0];
        if (!current()) return;
        var name = file.Name;
        await writes.RunAsync(async () =>
        {
            await using var input = await file.OpenReadAsync();
            await Task.Run(() => skills.CreateFromMarkdownAsync(name, input));
        });
    }
}
