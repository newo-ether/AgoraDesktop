using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint hwnd, uint message, nuint key, nint data);

    private static async Task LinuxInputAsync(params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/xdotool") { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new IOException();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException("Could not send X11 input.");
    }

    private async Task Snapshot(string label)
    {
        if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is not { Length: > 0 } directory) return;
        await Task.Delay(450);
        Directory.CreateDirectory(directory);
        using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
        snapshot.Render(window);
        snapshot.Save(Path.Combine(directory, $"{label}-{window.Width}.png"), PngBitmapEncoderOptions.Default);
    }

    private async Task WebUiPasswordAsync(bool narrow)
    {
        await UntilAsync(() => !Find<DesktopSettingsNavigation>("SettingsNavigation").IsTransitioning, "Sync page settled");
        if (narrow) Click("SettingsBack");
        string nav = narrow ? "SettingsHomewebui" : "SettingsNavwebui";
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "WebUI navigation");
        Click(nav);
        await UntilAsync(() => Lookup<Button>("WebUiPassword") is { IsLoaded: true }, "WebUI settings");
        var enable = Find<ToggleButton>("WebUiEnabled");
        Check(enable.IsEffectivelyEnabled && enable.IsChecked == false &&
              Find<Button>("WebUiHttps").IsEffectivelyEnabled && Find<TextBox>("WebUiPortInput").IsEffectivelyEnabled,
            "No password keeps WebUI options available");
        Click("WebUiEnabled");
        Check(enable.IsChecked == false, "WebUI stays off without a password");
        await UntilAsync(() => Find<MaterialSnackbar>("SettingsSnackbar").IsShowing, "Missing password notice on settings");
        await Snapshot("unset");
        Click("WebUiPassword");
        await UntilAsync(() => Lookup<TextBox>("WebUiPasswordNew") is { IsFocused: true }, "New password focused");
        var first = Find<TextBox>("WebUiPasswordNew");
        var second = Find<TextBox>("WebUiPasswordRepeat");
        var save = Find<Button>("SaveWebUiPassword");
        Check(first.PasswordChar != '\0' && second.PasswordChar != '\0' && !save.IsEnabled, "Password fields start masked");
        // Exercise each native backend. Keep input scoped to the fixture window.
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        async Task TypeDigits(TextBox input)
        {
            Check(input.IsFocused, "Password input owns keyboard focus");
            string expected = "";
            foreach (char digit in "12034567")
            {
                expected += digit;
                var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Observe(object? sender, TextChangedEventArgs args)
                {
                    if (input.Text == expected) received.TrySetResult();
                }
                input.TextChanged += Observe;
                try
                {
                    if (OperatingSystem.IsLinux())
                        await LinuxInputAsync("key", "--window", hwnd.ToString(), input == first ? digit.ToString() : "KP_" + digit);
                    else
                    {
                        int scan = digit == '0' ? 11 : digit - '0' + 1;
                        int key = digit;
                        if (input == second)
                        {
                            key = 0x60 + digit - '0';
                            scan = digit switch { '0' => 82, '1' => 79, '2' => 80, '3' => 81, '4' => 75, '5' => 76, '6' => 77, _ => 71 };
                        }
                        int data = (scan << 16) | 1;
                        if (!PostMessage(hwnd, 0x100, (nuint)key, data) ||
                            !PostMessage(hwnd, 0x101, (nuint)key, data | unchecked((int)0xc0000000)))
                            throw new InvalidOperationException("Could not send test digit");
                    }
                    await received.Task.WaitAsync(Limit);
                }
                finally { input.TextChanged -= Observe; }
            }
            Check(input.Text == "12034567", "Masked input accepts digits");
        }
        async Task ClickField(TextBox input)
        {
            var pos = input.TranslatePoint(new Point(40, input.Bounds.Height / 2), window)!.Value;
            int point = (int)(pos.X * window.RenderScaling) | ((int)(pos.Y * window.RenderScaling) << 16);
            if (OperatingSystem.IsLinux())
            {
                // XI2 discards synthetic core clicks. XTest is only allowed
                // on the explicitly isolated virtual display used by this suite.
                if (Environment.GetEnvironmentVariable("AGORA_XVFB_FIXTURE") != "1" || !window.IsActive)
                    throw new InvalidOperationException("Use the dedicated Xvfb test session.");
                await LinuxInputAsync("mousemove", "--window", hwnd.ToString(), (point & 65535).ToString(),
                    (point >> 16).ToString(), "click", "1");
            }
            else if (!PostMessage(hwnd, 0x200, 0, point) || !PostMessage(hwnd, 0x201, 1, point) ||
                !PostMessage(hwnd, 0x202, 0, point)) throw new InvalidOperationException("Could not click field");
            await UntilAsync(() => input.IsFocused, "Click focuses the password field");
        }
        // Click as the dialog enters, before the previous page has necessarily left the hit-test tree.
        await Task.Delay(140);
        await ClickField(first);
        await TypeDigits(first);
        Check(!save.IsEnabled, "Confirmation required");
        await Snapshot("digits");
        await UntilAsync(() => Find<Border>("PageDialogSurface").Opacity == 1, "Dialog entrance completed");
        await ClickField(second);
        await TypeDigits(second);
        await UntilAsync(() => save.IsEnabled, "Matching numeric passwords allow Save");
        await Snapshot("repeat");
        Click("CancelWebUiPassword");
        await UntilAsync(() => Lookup<TextBox>("WebUiPasswordNew") == null, "Password test cancelled");
    }
}
