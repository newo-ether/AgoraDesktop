using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string ConchGuideHeading = "What Is Conch?";
    private const string ConchGuideSummary = "Conch lets Agora run shell commands and work with files on your devices.";

    private Page OpenConchGuide(Page editor)
    {
        const string windows = "Set-ExecutionPolicy Bypass -Scope Process -Force; irm https://raw.githubusercontent.com/newo-ether/conch/main/scripts/install.ps1 | iex";
        const string unix = "curl -fsSL https://raw.githubusercontent.com/newo-ether/conch/main/scripts/install.sh | bash";
        const string source = "https://github.com/newo-ether/conch";
        string[] notes = [
            "Open an ordinary PowerShell window on the target Windows computer.",
            "Open a terminal as your normal Linux user. Default user mode does not need sudo.",
            "Open Termux on the target Android device. Installation uses the Termux user without root."
        ];
        Page? guide = null;
        guide = new Page(Get(ConchGuideHeading), () =>
        {
            if (_settingsPage != guide || _settingsNavigation is null) return;
            _settingsPage = editor;
            _settingsNavigation.Navigate(editor, false, RestoreSettingsFocus);
        }, () => ReducedMotion);

        var terminal = new TextBlock { FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        terminal.Bind(TextBlock.ForegroundProperty, terminal.GetResourceObservable("Muted"));
        var code = new MarkdownView();
        DesktopPillTabs? platforms = null;
        void Show(int selected)
        {
            platforms!.Select(selected);
            terminal.Text = Get(notes[selected]);
            string language = selected == 0 ? "powershell" : "bash";
            string command = selected == 0 ? windows : unix;
            code.Update(new string('~', 3) + language + "\n" + command + "\n~~~");
        }
        platforms = new DesktopPillTabs([Get("Windows"), Get("Linux"), Get("Termux")], "ConchInstall", ReducedMotion,
            selected => { if (_settingsPage == guide) Show(selected); });
        Show(0);
        var introduction = Page.Row("ConchIntroduction", "Conch", Get(ConchGuideSummary), RoundedIcons.Info, () => { });
        introduction.Focusable = introduction.IsHitTestVisible = false;
        guide.Body.Children.Add(Page.Group("Introduction", introduction));
        var finish = new TextBlock { FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap,
            Text = Get("Add the device with the service address and API key shown by the installer.") };
        finish.Bind(TextBlock.ForegroundProperty, finish.GetResourceObservable("Muted"));
        guide.Body.Children.Add(Page.Group("Installation",
            RemoteSettingsFields.Row("ConchPlatform", ShellDeviceIcons.Devices, "Target System", platforms, 12),
            Step(1, "Open the Terminal", terminal),
            Step(2, "Copy and Run the Command", code),
            Step(3, "Connect in Agora", finish)));
        guide.Body.Children.Add(Page.Group("Project Address", Page.Row("ConchSource", "GitHub", source[8..], RoundedIcons.Code,
            async () =>
            {
                if (_settingsPage != guide) return;
                try { if (!await Launcher.LaunchUriAsync(new Uri(source))) Notice(source); }
                catch (Exception) { Notice(source); }
            }, SettingsControls.Glyph(RoundedIcons.OpenInNew))));
        _settingsPage = guide;
        _settingsNavigation!.Navigate(guide, true, RestoreSettingsFocus);
        return guide;

        static Control Step(int index, string title, Control content)
        {
            var row = (Border)RemoteSettingsFields.Row("ConchStep" + index, RoundedIcons.Info, title, content, 0);
            var number = new TextBlock { Text = index.ToString(), TextAlignment = TextAlignment.Center,
                FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
            number.Bind(TextBlock.ForegroundProperty, number.GetResourceObservable("Primary"));
            ((Grid)row.Child!).Children[0] = number;
            return row;
        }
    }
}
