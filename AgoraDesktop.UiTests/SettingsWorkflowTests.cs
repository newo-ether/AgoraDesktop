using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class FixtureDevices : IAudioDevices
{
    public int DefaultOutput() => 1;
    public AudioEndpoint[] List(bool output) => output
        ? [new("out-a", "Monitor (USB Display Audio)", 0), new("out-b", "Studio USB", 1, IsHeadset: true)]
        : [new("mic-a", "Microphone Array (USB Audio)", 0), new("mic-b", "Headset Microphone (Bluetooth)", 1)];
    public int Number(bool output, string device) => throw new InvalidOperationException();
}

internal sealed class SettingsWorkflowTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task ModelDialogsAsync(DesktopRuntime runtime)
    {
        runtime.Settings.Update(root =>
        {
            root["titleGenerationEnabled"] = true;
            root["contextCompactPreserveSystemPrompt"] = false;
            root["subagentToolsEnabled"] = true;
        });
        async Task Open(string entry, string choice)
        {
            await UntilAsync(() => Lookup<Button>(entry) is { IsLoaded: true } &&
                !Find<DesktopSettingsNavigation>("SettingsNavigation").IsTransitioning, entry + " ready");
            Click(entry);
            await UntilAsync(() => Lookup<Button>(choice) is { IsLoaded: true } &&
                Find<Border>("PageDialogSurface").Opacity > .99, entry + " shown");
        }
        async Task Close(string cancel)
        {
            Click(cancel);
            await UntilAsync(() => Lookup<MaterialPageDialog>("PageDialogLayer") == null, cancel + " closed");
        }
        Click("SettingsNavtitlegen");
        await Open("SettingsTitleModel", "SettingsModelChoice");
        CheckModelRow(window.GetVisualDescendants().OfType<RadioButton>().First(row =>
            row.Name == "SettingsModelChoice" && row.Tag is string));
        await Close("CancelModelChoice");
        Click("SettingsNavcontext");
        await Open("SettingsCompactModel", "CompactSettingModel");
        CheckModelRow(Find<Button>("CompactSettingModel"));
        await Close("CancelCompactSettingModel");
        Click("SettingsNavsubagent");
        await Open("AgentAddModels", "ImageModelChoice");
        var option = Find<CheckBox>("ImageModelChoice");
        CheckModelRow(option, multiple: true);
        option.IsChecked = true;
        Click("ImageModelChoice");
        await Close("AddImageModels");
        await Open("AgentRecommendation", "ImageModelChoice");
        CheckModelRow(window.GetVisualDescendants().OfType<RadioButton>().First(row =>
            row.Name == "ImageModelChoice" && row.Tag is string { Length: > 0 }));
        await Close("CancelImageModel");
        runtime.Settings.Update(root =>
        {
            root["titleGenerationEnabled"] = false;
            root.Remove("contextCompactPreserveSystemPrompt");
            root.Remove("subagentToolsEnabled");
            root.Remove("subagentEnabledModels");
        });
    }

    internal async Task PromptNavigationAsync(DesktopRuntime runtime)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        async Task<TextBox> NewDraft()
        {
            Click("SettingsNavprompts");
            await UntilAsync(() => Ready() && Lookup<Button>("SettingsPromptAdd") is { IsLoaded: true }, "Prompt list ready");
            Click("SettingsPromptAdd");
            await UntilAsync(() => Lookup<Button>("PromptTemplateBlank") is { IsLoaded: true }, "Blank prompt available");
            Click("PromptTemplateBlank");
            await UntilAsync(() => Ready() && Lookup<TextBox>("PromptTitle") is { IsLoaded: true }, "Prompt draft ready");
            return Find<TextBox>("PromptTitle");
        }

        var original = runtime.ReadSystemPrompts().Select(prompt => prompt.Id).ToArray();
        var title = await NewDraft();
        title.Text = "草稿 · Żółć";
        foreach (var destination in new[] { "SettingsNavBack", "SettingsBack" })
        {
            Click(destination);
            await UntilAsync(() => Lookup<Button>("CancelPromptDiscard") is { IsLoaded: true },
                "Discard prompt draft asks for confirmation from " + destination);
            Click("CancelPromptDiscard");
            await UntilAsync(() => Lookup<Button>("CancelPromptDiscard") == null, "Cancelled discarding a prompt");
            Check(title.IsLoaded && title.Text == "草稿 · Żółć", "Cancelled navigation preserves a multilingual prompt draft");
        }
        Click("SettingsNavsearch");
        await UntilAsync(() => Lookup<Button>("ConfirmPromptDiscard") is { IsLoaded: true }, "Sidebar confirms discard");
        var stale = Find<Button>("ConfirmPromptDiscard");
        Find<Button>("SettingsNavBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Find<Button>("SavePromptEditor").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("ConfirmPromptDiscard");
        await UntilAsync(() => Ready() && !title.IsLoaded && Lookup<Button>("AccessPastConversations") is { IsLoaded: true },
            "Only the confirmed destination opens");
        Check(original.SequenceEqual(runtime.ReadSystemPrompts().Select(prompt => prompt.Id)),
            "Discard and delayed Save under a confirmation leave the prompt list unchanged");
        var second = await NewDraft();
        second.Text = "保存 · Żółć";
        stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("SavePromptEditor");
        await UntilAsync(() => Ready() && !second.IsLoaded && Lookup<Button>("SettingsPromptAdd") is { IsLoaded: true },
            "Successful prompt save returns directly without asking to discard");
        var saved = runtime.ReadSystemPrompts().Single(prompt => !original.Contains(prompt.Id));
        Check(saved.Title == "保存 · Żółć", "Only the current prompt was saved");
        runtime.DeleteSystemPrompt(saved.Id, runtime.ReadSystemPromptDefinition(saved.Id));
    }

    internal async Task VoiceSettingsAsync(DesktopRuntime runtime)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        var old = runtime.ReadVoice(false);
        Click("SettingsNavvoice");
        await UntilAsync(() => Lookup<Button>("VoiceInput") is { IsLoaded: true } && Ready(), "Voice category opens");
        Click("VoiceInput");
        await UntilAsync(() => Lookup<Button>("AddVoice") is { IsLoaded: true } && Ready(), "Recognizers available");
        async Task CheckAudioRowAsync(string key, string direction)
        {
            var deviceRow = Find<Button>(key);
            await UntilAsync(() => deviceRow.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.Text == UiText.Get("System Default") && t.LineHeight == 18 && t.MaxLines == 1 &&
                t.FontWeight == Avalonia.Media.FontWeight.Medium && Equals(t.Foreground, window.Resources["Primary"])) &&
                deviceRow.Bounds.Height >= 72, "Audio row has supporting text and primary dropdown value");
            if (Environment.GetEnvironmentVariable("AGORA_VOICE_SCREEN_DIR") is { } dir)
            {
                using var shot = new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(deviceRow.Bounds.Size, 1));
                shot.Render(deviceRow);
                shot.Save(Path.Combine(dir, $"{direction}-{window.Width}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
        }
        await CheckAudioRowAsync("VoiceInputDevice", "input");
        foreach (var (item, device) in new[] { (2, "mic-b"), (0, "auto"), (1, "mic-a"), (0, "auto") })
        {
            var previous = Find<Button>("VoiceEnable");
            Click("VoiceInputDevice");
            ClickMenuItem(await MenuAsync("Microphone choices open"), "VoiceInputDevice" + item);
            await UntilAsync(() => !previous.IsLoaded && Lookup<Button>("VoiceEnable") is { IsLoaded: true } &&
                Lookup<Button>("VoiceInputDevice") is { IsLoaded: true } && runtime.ReadVoice(false).InputDevice == device,
                "Microphone selection redraws the current controls for " + device);
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(runtime.ReadVoice(false).Enabled == old.Enabled, "Replaced voice switch cannot change the current setting");
        }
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
        var added = result.Profiles.Last();
        Click("VoiceProfile");
        await UntilAsync(() => Lookup<Button>("VoiceEnable") is { IsLoaded: true } &&
            runtime.ReadVoice(false).Active?.Id == added.Id, "Recognizer selection keeps its settings visible");
        var page = Find<Button>("AddVoice").GetVisualAncestors().OfType<DesktopSettingsPage>().First();
        await CheckDeletionShutdownAsync(page);
        var options = page.GetVisualDescendants().OfType<Button>()
            .Single(row => row.Name == "VoiceProfile" && Equals(row.Tag, added.Id))
            .GetVisualDescendants().OfType<Button>().Single(button => button.Name == "VoiceProfileOptions");
        options.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Lookup<Button>("DeleteVoice") is { IsEffectivelyVisible: true }, "Voice deletion available");
        Click("DeleteVoice");
        await UntilAsync(() => Lookup<Button>("ConfirmMcpDelete") is { IsLoaded: true }, "Voice deletion awaits consent");
        var settled = ((ISettingsSurface)window).Writes.Pending;
        Check(!settled.IsCompleted, "Voice confirmation holds an exit barrier");
        runtime.DeleteVoice(false, added.Id);
        runtime.SaveVoice(false, added, null);
        Click("ConfirmMcpDelete");
        await settled.WaitAsync(Limit);
        await UntilAsync(() => Lookup<Button>("ConfirmMcpDelete") == null, "Stale voice confirmation closes");
        Check(runtime.ReadVoice(false).Profiles.Contains(added), "Recreated voice profile survives an older confirmation");
        runtime.DeleteVoice(false, added.Id);
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("VoiceOutput") is { IsLoaded: true } && Ready(), "Voice overview returns");
        var synth = new VoiceProfile(Guid.NewGuid().ToString("D"), "Fixture TTS", "SYSTEM");
        runtime.SaveVoice(true, synth, null);
        Click("VoiceOutput");
        await UntilAsync(() => Lookup<Button>("VoiceProfile") is { IsLoaded: true } && Ready(), "Synthesizers available");
        await CheckAudioRowAsync("VoiceOutputDevice", "output");
        Click("VoiceOutputDevice");
        ClickMenuItem(await MenuAsync("Playback choices open"), "VoiceOutputDevice1");
        await UntilAsync(() => runtime.ReadVoice(true).OutputDevice == "out-a" &&
            runtime.ReadVoice(false).InputDevice == "auto" && Lookup<Button>("VoiceEnable") is { IsLoaded: true },
            "Speaker selection changes only the output");
        Click("VoiceOutputDevice");
        ClickMenuItem(await MenuAsync("Playback choices reopen"), "VoiceOutputDevice0");
        await UntilAsync(() => runtime.ReadVoice(true).OutputDevice == "auto" &&
            Lookup<Button>("VoiceEnable") is { IsLoaded: true }, "System Default restores output");
        var before = Find<Button>("VoiceEnable");
        Click("VoiceProfile");
        await UntilAsync(() => !before.IsLoaded && Lookup<Button>("VoiceEnable") is { IsLoaded: true } &&
            runtime.ReadVoice(true).Active?.Id == synth.Id, "Synthesizer selection rebuilds the output controls");
        runtime.DeleteVoice(true, synth.Id);
    }

    private async Task CheckDeletionShutdownAsync(DesktopSettingsPage page)
    {
        ISettingsSurface surface = window;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        Task<bool> Commit()
        {
            writes++;
            entered.TrySetResult();
            return release.Task;
        }
        foreach (bool cancel in new[] { false, true })
        {
            var owner = new SettingsWrites();
            var question = SettingsConfirmation.Compact(surface.ReducedMotion, "Delete", "Fixture", "Cancel", "Delete");
            var pending = owner.DeleteAsync(surface, page, question, Commit);
            await UntilAsync(() => Lookup<Button>("CancelMcpDelete") is { IsLoaded: true }, "Pending deletion dialog mounted");
            if (cancel) Click("CancelMcpDelete");
            await owner.CloseAsync().WaitAsync(Limit);
            Check(!await pending && writes == 0 && !surface.DialogOpen,
                cancel ? "Cancelled deletion never writes on exit" : "Unanswered deletion never writes or stalls exit");
        }

        var accepting = new SettingsWrites();
        Task<bool> Start() => accepting.DeleteAsync(surface, page,
            SettingsConfirmation.Destructive(surface.ReducedMotion, "Delete Shell Device?", "Fixture", "Delete"), Commit);
        var accepted = Start();
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Device confirmation mounted");
        Click("ConfirmShellDialog");
        var first = accepting.CloseAsync();
        var second = accepting.CloseAsync();
        await entered.Task.WaitAsync(Limit);
        Check(!first.IsCompleted && !second.IsCompleted && !accepted.IsCompleted && !await Start() && writes == 1,
            "Both exits await one accepted write and reject new dialogs");
        release.SetResult(true);
        await Task.WhenAll(accepted, first, second).WaitAsync(Limit);
        Check(await accepted && writes == 1 && !surface.DialogOpen, "One successful deletion releases both exit requests");
    }

    internal async Task StorageSettingsAsync()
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

    internal static async Task CheckArchiveActivityAsync()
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
