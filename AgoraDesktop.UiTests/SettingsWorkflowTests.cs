using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private async Task VoiceSettingsAsync(DesktopRuntime runtime)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        var old = runtime.ReadVoice(false);
        Click("SettingsNavvoice");
        await UntilAsync(() => Lookup<Button>("VoiceInput") is { IsLoaded: true } && Ready(), "Voice category opens");
        Click("VoiceInput");
        await UntilAsync(() => Lookup<Button>("AddVoice") is { IsLoaded: true } && Ready(), "Recognizers available");
        var oldToggle = Find<Button>("VoiceEnable");
        Click("AddVoice");
        await UntilAsync(() => Lookup<Button>("VoiceTypeSYSTEM") is { IsLoaded: true }, "Local recognizer choice");
        Click("VoiceTypeSYSTEM");
        await UntilAsync(() => Lookup<TextBox>("VoiceLabel") is { IsLoaded: true } && Ready(), "Voice draft opened");
        var label = Find<TextBox>("VoiceLabel");
        var save = Find<Button>("VoiceSave");
        label.Text = "Fixture · 语音";
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("CancelMcpDiscard") is { IsLoaded: true }, "Voice draft asks before discard");
        Click("CancelMcpDiscard");
        await UntilAsync(() => Lookup<Button>("CancelMcpDiscard") == null, "Continue editing the voice draft");
        Check(label.Text == "Fixture · 语音" && runtime.ReadVoice(false).Profiles.Length == old.Profiles.Length,
            "Keeping the voice draft retains multilingual input without saving");
        Click("VoiceSave");
        await UntilAsync(() => !label.IsLoaded && Lookup<Button>("AddVoice") is { IsLoaded: true } && Ready(),
            "Voice save returns to recognizers");
        label.Text = "Obsolete";
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        oldToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var result = runtime.ReadVoice(false);
        Check(result.Enabled == old.Enabled && result.Profiles.Length == old.Profiles.Length + 1 &&
            result.Profiles.Last() is { Name: "Fixture · 语音", Cloud: false },
            "Detached voice controls cannot rewrite the saved profile or activate recording");
        runtime.DeleteVoice(false, result.Profiles.Last().Id);
    }

    private async Task StorageSettingsAsync()
    {
        Click("SettingsNavdata");
        await UntilAsync(() => Lookup<Button>("SettingsStorage") is { IsLoaded: true }, "Storage action mounted");
        var old = Find<Button>("SettingsStorage");
        Click("SettingsStorage");
        await UntilAsync(() => Lookup<Button>("DeleteSelectedChats") is { IsLoaded: true } &&
            !Find<DesktopSettingsNavigation>("SettingsNavigation").IsTransitioning, "Storage page navigation completed");
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("SettingsStorage") is { IsLoaded: true } &&
            Lookup<Button>("DeleteSelectedChats") == null, "Returning to data removes the storage page");
        old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Lookup<Button>("DeleteSelectedChats") == null, "An obsolete storage row cannot reopen the page");
    }

    private static async Task CheckArchiveActivityAsync()
    {
        var activity = new ArchiveActivity();
        using var picker = activity.TryPick();
        Check(picker != null && activity.TryPick() == null, "Archive and backup pickers cannot overlap");
        int started = 0;
        Task Start() { started++; return Task.CompletedTask; }
        await activity.RunAsync(Start);
        await activity.RunAsync(Start, picker);
        Check(started == 1, "Only the owning picker can start archive work");
        picker!.Dispose();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default, secondToken = default;
        var older = activity.ReadReportAsync(token => { firstToken = token; return first.Task; });
        var newer = activity.ReadReportAsync(token => { secondToken = token; return second.Task; });
        Check(!activity.Busy, "Storage reports leave settings navigation available");
        var close = activity.CloseAsync();
        var repeated = activity.CloseAsync();
        await activity.RunAsync(Start);
        Check(!close.IsCompleted && firstToken.IsCancellationRequested && secondToken.IsCancellationRequested &&
            started == 1 && activity.TryPick() == null, "Shutdown cancels scans and rejects new archive operations");
        second.SetResult();
        await newer.WaitAsync(Limit);
        Check(!close.IsCompleted && !repeated.IsCompleted, "Both exits wait for the superseded storage scan");
        first.SetResult();
        await Task.WhenAll(older, close, repeated).WaitAsync(Limit);
        Check(!activity.Busy, "Shutdown joins all storage scans before the store is disposed");
    }
}
