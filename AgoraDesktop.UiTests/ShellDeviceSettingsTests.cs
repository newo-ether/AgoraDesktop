using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private async Task ShellDevicesAsync(DesktopRuntime runtime)
    {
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
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("SettingsDevice") is { IsEffectivelyVisible: true, Bounds.Height: > 0 } &&
            Lookup<Control>("DeviceName") == null, "leaving the editor restores device controls");
        Click("ShellDeviceOptions");
        await UntilAsync(() => Lookup<Button>("EditShellDevice") is { IsEffectivelyVisible: true },
            "device menu remains live after toggling");
        Click("EditShellDevice");
        await UntilAsync(() => Lookup<Control>("DeviceName") is { IsEffectivelyVisible: true } &&
            Lookup<Control>("SettingsDevice") == null, "device editor opened");
        Check(Lookup<Control>("DeviceEnabled") == null, "device editor does not duplicate the list switch");
        runtime.RemoveConch("demo-conch");
        runtime.RemoveSsh("demo-ssh");
        runtime.Settings.Update(root => root["shellEnabled"] = wasEnabled);
    }
}
