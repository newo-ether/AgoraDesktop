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
            var dialog = new MaterialBottomSheet("Add Skill", ReducedMotion);
            dialog.AddOption("ImportSkillMarkdown", "From Markdown File", "Import an existing Markdown skill file.", RoundedIcons.Description, "import");
            dialog.AddOption("CreateSkillManually", "Create Manually", "Create a skill with a name, description, and instructions.", RoundedIcons.Edit, "create");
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
