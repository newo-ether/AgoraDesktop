using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class SystemPromptPickerTests(MainWindow host, FakeProvider testProvider) : WindowFixture(host, testProvider)
{
    internal async Task RunAsync(DesktopRuntime runtime)
    {
        var shell = window.FindControl<Grid>("Shell")!;
        var dialogs = new PageDialogs(shell, () => { }, () => { });
        var menus = new PageMenus(shell, dialogs, () => true, () => { });
        var notices = new List<string>();
        var picker = new SystemPromptPicker(runtime, runtime.Settings.ReadActivePromptId, dialogs, menus,
            () => false, () => true, () => window.ClientSize.Height, notices.Add);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<string?>();
        async Task Apply(string? value)
        {
            applied.Add(value);
            if (applied.Count == 1)
            {
                await release.Task;
                throw new InvalidOperationException("fixture");
            }
        }
        var initial = picker.SelectAsync(null, Apply);
        await UntilAsync(() => Lookup<Button>("CancelSystemPrompt")?.IsLoaded == true, "prompt picker opens");
        Click("CancelSystemPrompt");
        await initial.WaitAsync(Limit);
        Check(applied.Count == 0 && dialogs.Current == null, "Cancelling does not update a chat or a task");

        var selection = picker.SelectAsync(null, Apply);
        await UntilAsync(() => Lookup<Button>("CreateSystemPrompt")?.IsLoaded == true, "prompt creation available");
        Click("CreateSystemPrompt");
        await UntilAsync(() => Lookup<TextBox>("PromptTitle")?.IsLoaded == true, "picker hands off to prompt editor");
        Find<TextBox>("PromptTitle").Text = "Voice and drawer fixture";
        Click("SavePromptEditor");
        await UntilAsync(() => Lookup<Button>("SaveSystemPrompt")?.IsLoaded == true, "saved prompt reopens chooser");
        var saved = runtime.ReadSystemPrompts().Single(prompt => prompt.Title == "Voice and drawer fixture");
        Check(applied.Count == 0, "Creating a prompt still requires explicit application");
        var save = Find<Button>("SaveSystemPrompt");
        Click("SaveSystemPrompt");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(dialogs.Submitting && !save.IsEnabled && applied.SequenceEqual([saved.Id]),
            "Pending prompt assignment cannot be submitted twice");
        release.SetResult();
        await UntilAsync(() => !dialogs.Submitting && save.IsEnabled, "failed prompt assignment re-enables retry");
        Check(notices.SequenceEqual(["fixture"]) && dialogs.Current != null, "failed prompt assignment keeps chooser open");
        Click("SaveSystemPrompt");
        await selection.WaitAsync(Limit);
        Check(applied.SequenceEqual([saved.Id, saved.Id]) && dialogs.Current == null, "retry applies the new prompt");
        runtime.DeleteSystemPrompt(saved.Id, runtime.ReadSystemPromptDefinition(saved.Id));
    }
}
