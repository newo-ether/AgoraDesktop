using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task AddSkillAsync()
    {
        if (_instructionOperation || _pageDialog is not null) return;
        if (_settingsPage is not { } page) return;
        long epoch = _instructionLoadEpoch;
        _instructionOperation = true;
        string? choice = null;
        try
        {
            var dialog = new WebPageDialog(UiText.Get("Add Skill"), ReducedMotion) { PreferredWidth = 640 };
            dialog.Surface.VerticalAlignment = VerticalAlignment.Bottom;
            dialog.Surface.CornerRadius = new CornerRadius(28, 28, 0, 0);
            dialog.Section.Margin = new Thickness(0, 0, 0, 24);
            var heading = (TextBlock)dialog.Section.Children[0];
            heading.FontSize = 22;
            heading.LineHeight = 28;
            heading.Margin = new Thickness(24, 8, 24, 16);
            var handle = new Border { CornerRadius = new CornerRadius(2),
                Width = 32, Height = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22) };
            handle.Bind(Border.BackgroundProperty, this.GetResourceObservable("Muted"));
            dialog.Section.Children.Insert(0, handle);
            void Option(string name, string title, string description, string icon, string result)
            {
                var row = DesktopSettingsPage.Row(name, UiText.Get(title), UiText.Get(description), icon,
                    () => dialog.Dismiss(result), tonal: false);
                row.Margin = new Thickness(8, 0);
                row.Padding = new Thickness(8, 16);
                row.CornerRadius = new CornerRadius(24);
                dialog.Section.Children.Add(row);
            }
            Option("ImportSkillMarkdown", "From Markdown File", "Import an existing Markdown skill file.", RoundedIcons.Description, "import");
            Option("CreateSkillManually", "Create Manually", "Create a skill with a name, description, and instructions.", RoundedIcons.Edit, "create");
            choice = await OpenPageDialogAsync(dialog, dialog);
            if (!InstructionPageCurrent(page, true, epoch)) return;
            if (choice == "import")
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = UiText.Get("From Markdown File"), AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown", "text/plain", "application/octet-stream"] }]
                });
                if (files.Count == 0) return;
                using var file = files[0];
                if (!InstructionPageCurrent(page, true, epoch)) return;
                await using var input = await file.OpenReadAsync();
                await Task.Run(() => _runtime.Skills.CreateFromMarkdownAsync(file.Name, input));
            }
        }
        catch (Exception error) { Notice(error.Message); return; }
        finally
        {
            _instructionOperation = false;
            if (choice != "create" && InstructionPageCurrent(page, true, epoch)) await RenderInstructionSettingsAsync(true);
        }
        if (choice == "create") await EditInstructionAsync(true, null);
    }
}
