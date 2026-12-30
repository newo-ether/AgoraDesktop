using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ShellDeviceSettingsTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task ShellDevicesAsync(DesktopRuntime runtime)
    {
        Check(ProviderKeySummary.Mask("") == "" && ProviderKeySummary.Mask("tiny") == "••••••••" &&
            ProviderKeySummary.Mask("abcd-hidden-wxyz") == "abcd••••••••wxyz",
            "provider preview distinguishes missing, short and masked keys");
        bool wasEnabled = runtime.ShellEnabled;
        runtime.Settings.Update(root => root["shellEnabled"] = true);
        runtime.SaveConch(new("demo-conch", "Lab", new("https://example.invalid/"), true), "fixture");
        runtime.SaveSsh(new("demo-ssh", "Remote", "example.invalid", 22, "user", "SHA256:fixture"), "fixture");
        Click("SettingsNavshell");
        await UntilAsync(() => Lookup<Button>("SettingsSshDevice") is { IsEffectivelyVisible: true, Bounds.Height: > 0 },
            "Shell settings show both device rows");
        ToggleButton Toggle(string row) => Find<Button>(row).GetVisualDescendants().OfType<ToggleButton>()
            .Single(b => b.Name == "DeviceEnabled");
        var conch = Toggle("SettingsDevice");
        var ssh = Toggle("SettingsSshDevice");
        Check(conch.IsChecked == true && ssh.IsChecked == false, "device switches reflect per-protocol settings");
        void Tap(ToggleButton toggle)
        {
            Check(toggle.IsEffectivelyVisible && toggle.IsEffectivelyEnabled && toggle.Bounds.Width >= 32,
                "device list has a visible independent switch");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Lookup<Button>("EditShellDevice") == null && Lookup<Control>("DeviceName") == null,
                "device switch does not open another action");
        }
        Tap(conch);
        Tap(ssh);
        Check(!runtime.ConchConfigurations.Single().Enabled && runtime.SshConfigurations.Single().Enabled,
            "device switches change only the selected host");
        Tap(conch);
        Tap(ssh);
        Check(runtime.ConchConfigurations.Single().Enabled && !runtime.SshConfigurations.Single().Enabled,
            "second toggle reuses session credentials");
        Click("SettingsSshDevice");
        await UntilAsync(() => Lookup<TextBox>("DeviceName") is { IsEffectivelyVisible: true, Text: "Remote" } &&
            Lookup<Control>("SettingsDevice") == null, "the disabled SSH row goes straight to its own editor");
        Check(!runtime.SshConfigurations.Single().Enabled && Lookup<Button>("EditShellDevice") == null,
            "direct edit neither enables the device nor opens a popup");
        Check(Find<TextBox>("SshPassword") is { Text: "fixture", PasswordChar: '•' },
            "editing SSH displays a masked saved password");
        var oldName = Find<TextBox>("DeviceName");
        var oldSave = Find<Button>("SettingsEditorSave");
        runtime.SaveSsh(runtime.SshConfigurations.Single(), "replacement");
        oldName.Text = "Edited before replacement";
        Click("SettingsEditorSave");
        Check(oldName.IsLoaded && oldName.Text == "Edited before replacement" &&
            runtime.SshConfigurations.Single().Name == "Remote" && Find<TextBox>("SshPassword").Text == "fixture",
            "an open editor keeps its draft without acquiring or overwriting replacement credentials");
        oldName.Text = "Remote";
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("SettingsDevice") is { IsEffectivelyVisible: true, Bounds.Height: > 0 } &&
            Lookup<Control>("DeviceName") == null, "leaving the editor restores device controls");
        oldName.Text = "Obsolete editor";
        oldSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ssh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(runtime.SshConfigurations.Single() is { Name: "Remote", Enabled: false },
            "Obsolete device editor and switch cannot change the restored device list");
        Click("SettingsAddDevice");
        await UntilAsync(() => Lookup<Button>("ConchGuideEntry") is { IsLoaded: true }, "New device help available");
        var draft = Find<TextBox>("DeviceName");
        Check(string.IsNullOrEmpty(Find<TextBox>("DeviceKey").Text), "empty credentials have no synthetic dots");
        draft.Text = "Uncommitted fixture";
        Click("ConchGuideEntry");
        await UntilAsync(() => Lookup<Button>("ConchIntroduction") is { IsLoaded: true } && !draft.IsLoaded,
            "Device help temporarily replaces the editor");
        Click("SettingsBack");
        await UntilAsync(() => draft.IsLoaded && Lookup<Button>("ConchIntroduction") == null,
            "Device editor resumes after help");
        Check(draft.Text == "Uncommitted fixture", "Device guide preserves the current unsaved draft");
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("ConfirmShellDialog") is { IsLoaded: true }, "Unsaved device requires consent");
        Click("ConfirmShellDialog");
        await UntilAsync(() => Lookup<Button>("SettingsDevice") is { IsLoaded: true } && !draft.IsLoaded,
            "Discard returns to the device list");
        Check(runtime.ConchConfigurations.Count == 1 && runtime.SshConfigurations.Count == 1,
            "Discarding the new device keeps existing entries unchanged");
        Click("ShellDeviceOptions");
        await UntilAsync(() => Lookup<Button>("EditShellDevice") is { IsEffectivelyVisible: true },
            "device menu remains live after toggling");
        Click("EditShellDevice");
        await UntilAsync(() => Lookup<Control>("DeviceName") is { IsEffectivelyVisible: true } &&
            Lookup<Control>("SettingsDevice") == null, "device editor opened");
        Check(Lookup<Control>("DeviceEnabled") == null, "device editor does not duplicate the list switch");
        var key = Find<TextBox>("DeviceKey");
        Check(key.Text == "fixture" && key.PasswordChar == '•', "Conch editor restores the masked key");
        Click("DeviceKeyVisibility");
        Check(key.PasswordChar == '\0', "the eye reveals the saved key");
        Click("DeviceKeyVisibility");
        Check(key.PasswordChar == '•', "the eye masks the saved key again");
        Find<TextBox>("DeviceUrl").Text = "https://another.invalid/";
        Check(string.IsNullOrEmpty(key.Text), "an edited endpoint cannot inherit a saved key");
        Find<TextBox>("DeviceUrl").Text = "https://example.invalid/";
        key.Text = "fixture";
        runtime.RemoveConch("demo-conch");
        runtime.RemoveSsh("demo-ssh");
        runtime.Settings.Update(root => root["shellEnabled"] = wasEnabled);
    }
}
