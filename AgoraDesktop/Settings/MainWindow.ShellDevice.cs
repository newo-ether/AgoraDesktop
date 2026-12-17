using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Controls;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void EditDevice(ConchServerConfiguration? original, SshServerConfiguration? ssh = null)
    {
        bool useSsh = ssh is not null;
        bool adding = original is null && ssh is null;
        string id = original?.Id ?? ssh?.Id ?? Guid.NewGuid().ToString("N");
        var name = ManagementInput("DeviceName", original?.Name ?? ssh?.Name);
        var description = ManagementInput("DeviceDescription", original?.Description ?? ssh?.Description);
        var url = ManagementInput("DeviceUrl", original?.Endpoint.ToString());
        var key = ManagementInput("DeviceKey", secret: true);
        bool enabled = original?.Enabled == true || ssh?.Enabled == true;
        key.PlaceholderText = UiText.Get(_runtime.HasConchSession(id)
            ? "Leave blank to keep the current session key" : "Current session only");
        var host = ManagementInput("SshHost", ssh?.Host);
        var port = ManagementInput("SshPort", (ssh?.Port ?? 22).ToString());
        var user = ManagementInput("SshUsername", ssh?.Username);
        var pin = ManagementInput("SshFingerprint", ssh?.HostKey);
        pin.PlaceholderText = "SHA256:…";
        pin.IsReadOnly = true;
        host.TextChanged += (_, _) => { if (host.Text?.Trim() != ssh?.Host) pin.Text = ""; };
        port.TextChanged += (_, _) => { if (port.Text?.Trim() != ssh?.Port.ToString()) pin.Text = ""; };
        var password = ManagementInput("SshPassword", secret: true);
        var privateKey = ManagementInput("SshPrivateKey", multi: true, secret: true);
        var passphrase = ManagementInput("SshPassphrase", secret: true);
        privateKey.PlaceholderText = password.PlaceholderText = UiText.Get(_runtime.HasSshSession(id)
            ? "Leave blank to retain session credentials" : "Current session only");
        static string TextOf(TextBox input) => (input.Text ?? "").Trim();
        int Port() => int.TryParse(port.Text, out int number) && number is > 0 and <= 65535
            ? number : throw new ArgumentException(UiText.Get("Enter a valid port."));
        Page? editor = null;
        async Task<bool> VerifyPinAsync()
        {
            var selectedHost = TextOf(host);
            int selectedPort = Port();
            string fingerprint = await DesktopRuntime.ProbeSshFingerprintAsync(selectedHost, selectedPort, default);
            if (!ReferenceEquals(editor, _settingsPage) || TextOf(host) != selectedHost || Port() != selectedPort) return false;
            var dialog = new WebPageDialog(UiText.Get("Verify SSH Host Key"), ReducedMotion);
            var cancel = PageDialogAction("Cancel", "CancelFingerprint");
            var confirm = PageDialogAction(UiText.Get("Trust & Pin"), "ConfirmFingerprint");
            cancel.Click += (_, _) => dialog.Dismiss();
            confirm.Click += (_, _) => dialog.Dismiss("pin");
            dialog.Section.Children.Add(new TextBlock
            {
                Text = UiText.Get("Confirm this fingerprint matches your server before trusting it. Pinning protects against man-in-the-middle attacks.")
                    + "\n\n" + selectedHost + ":" + selectedPort + "\n" + fingerprint,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
            dialog.Section.Children.Add(dialog.Footer);
            if (await OpenPageDialogAsync(dialog, cancel) == "pin" && ReferenceEquals(editor, _settingsPage) &&
                TextOf(host) == selectedHost && Port() == selectedPort)
            {
                pin.Text = fingerprint;
                return true;
            }
            return false;
        }
        EditManagement("shell", adding ? "Add Device" : "Edit Device", page =>
        {
            var rows = new List<Control> { Field(UiText.Get("Name"), RoundedIcons.Label, name),
                Field(UiText.Get("Description"), RoundedIcons.DataObject, description),
                Page.Switch("DeviceEnabled", "Enabled", "Allow Shell to use this device", RoundedIcons.Terminal,
                    () => enabled, () => enabled = !enabled) };
            var conch = Page.Group("Conch", Field(UiText.Get("Server URL"), RoundedIcons.Link, url), Field(UiText.Get("API Key"), RoundedIcons.Key, key));
            var credential = Page.Group("SSH", Field(UiText.Get("SSH Host"), RoundedIcons.Link, host), Field(UiText.Get("Port"), RoundedIcons.DataObject, port),
                Field(UiText.Get("Username"), RoundedIcons.Label, user), Field(UiText.Get("Password"), RoundedIcons.Key, password),
                Field(UiText.Get("Private Key"), RoundedIcons.Key, privateKey), Field(UiText.Get("Passphrase"), RoundedIcons.Key, passphrase));
            editor = page;
            var verify = Page.Group("Verify SSH Host Key", Field(UiText.Get("Host key fingerprint"), RoundedIcons.Key, pin),
                Page.Add("VerifySshKey", "Verify & Pin Host Key", async () =>
                {
                    try { await VerifyPinAsync(); }
                    catch (Exception error) { Notice(error.Message); }
                }));
            void Refresh()
            {
                conch.IsVisible = !useSsh;
                credential.IsVisible = verify.IsVisible = useSsh;
            }
            if (adding)
            {
                DesktopPillTabs? tabs = null;
                tabs = new DesktopPillTabs(["Conch", "SSH"], "DeviceType", ReducedMotion, index =>
                {
                    useSsh = index == 1;
                    tabs!.Select(index);
                    Refresh();
                });
                tabs.Select(0, false);
                rows.Insert(0, Page.IconFieldRow("DeviceProtocol", RoundedIcons.DataObject, UiText.Get("Type"), tabs));
            }
            page.Body.Children.Add(Page.Group("Device", rows.ToArray()));
            page.Body.Children.Add(conch);
            page.Body.Children.Add(credential);
            page.Body.Children.Add(verify);
            Refresh();
        }, async () =>
        {
            if (useSsh && enabled && TextOf(pin).Length == 0 && !await VerifyPinAsync())
                throw new InvalidOperationException(UiText.Get("Host key not pinned; vulnerable to interception"));
            if (useSsh)
                _runtime.SaveSsh(new(id, TextOf(name), TextOf(host), Port(), TextOf(user), TextOf(pin), enabled, TextOf(description)),
                    password.Text, privateKey.Text, passphrase.Text);
            else _runtime.SaveConch(new(id, TextOf(name), new Uri(TextOf(url), UriKind.Absolute), enabled, TextOf(description)), key.Text);
        }, adding ? null : () =>
        {
            if (useSsh) _runtime.RemoveSsh(id);
            else _runtime.RemoveConch(id);
            return Task.CompletedTask;
        });
    }
}
