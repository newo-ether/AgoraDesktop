using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class WebUiSettings(WebUiService service, ISettingsSurface surface)
{
    private int revision;

    public void Render(Page page)
    {
        int current = ++revision;
        bool Current() => current == revision && surface.IsCurrent(page);
        async Task Change(Func<Task> run)
        {
            if (!Current()) return;
            try { await run(); }
            catch (Exception e) { if (surface.IsCurrent(page)) surface.Notice(Get(e.Message)); }
            // Concurrent service changes are serialized by the service. Always
            // project the latest committed settings, even after a sibling redraw.
            if (surface.IsCurrent(page)) Render(page);
        }
        page.Body.Children.Clear();
        string passwordTitle = Get(service.HasPassword ? "Change Password" : "Set Password");
        string required = Get("Set a password below to turn on WebUI.");
        string status = !service.HasPassword ? required
            : service.Enabled ? Get("Running on port %1$d").Replace("%1$d", service.Port.ToString())
            : service.Error is { } error ? Get("Could not start: %1$s").Replace("%1$s", error)
            : Get("Off. While Agora is open, browsers on this computer and the private network can connect with your password.");
        var enable = Page.SwitchAsync("WebUiEnabled", "Enable WebUI", status, SettingsSymbols.Web,
            () => service.Enabled, () =>
            {
                if (!Current()) return Task.CompletedTask;
                if (!service.Enabled && !service.HasPassword) { surface.Notice(required); return Task.CompletedTask; }
                return Change(() => service.SetEnabledAsync(!service.Enabled));
            });
        enable.MinHeight = 80;
        var password = Page.Row("WebUiPassword", passwordTitle, Get(service.HasPassword
            ? "Set. Changing it signs every browser out." : "Required before WebUI can turn on"),
            RoundedIcons.Key, async () =>
            {
                if (!Current()) return;
                if (await WebUiPasswordAsync(passwordTitle) is { } value)
                    await Change(() => service.SetPasswordAsync(value));
            });

        var port = Fields.Input("WebUiPortInput", service.Port.ToString());
        port.MaxLength = 5;
        AutomationProperties.SetName(port, Get("Port"));
        var outline = Fields.Outlined(port);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (Current() && int.TryParse(port.Text, out var value) &&
                value is >= 1024 and <= 65535 && value != service.Port)
                await Change(() => service.SetPortAsync(value));
        };
        port.DetachedFromVisualTree += (_, _) => timer.Stop();
        port.TextChanged += (_, _) =>
        {
            timer.Stop();
            if (!Current()) return;
            string digits = new((port.Text ?? "").Where(char.IsAsciiDigit).Take(5).ToArray());
            if (digits != port.Text) port.Text = digits;
            bool valid = int.TryParse(digits, out var value) && value is >= 1024 and <= 65535;
            outline.SetError(!valid);
            if (valid && value != service.Port) timer.Start();
        };
        var portPanel = new StackPanel { Spacing = 8, Children =
            { WebUiDescription("1024 to 65535. Changing it restarts the server."), outline } };
        page.Body.Children.Add(Page.Group("WebUI", enable, password,
            Fields.Row("WebUiPort", WebUiIcons.Numbers, "Port", portPanel, 4)));

        var links = new StackPanel { Spacing = 8, Children = { WebUiDescription(!service.Enabled
            ? "Addresses appear here while WebUI is running."
            : service.Addresses.Count == 0 ? "No network address found."
            : "Open one of these addresses in a browser on the same network.") } };
        if (service.Enabled)
            links.Children.Add(new SelectableTextBlock { FontSize = 16, LineHeight = 24, LetterSpacing = .5,
                Text = string.Join("\n", service.Addresses), TextWrapping = TextWrapping.Wrap });
        var access = new List<Control> { Fields.Row("WebUiLinks", RoundedIcons.Link, "Links", links, 4) };
        if (!service.Https)
            access.Add(Fields.FieldGroup("WebUiHttpWarning", WebUiIcons.Warning, WebUiDescription(
                "HTTP is not encrypted. Anyone on the same network can read the password and the conversations. Use it only on networks you trust, such as Tailscale.")));
        page.Body.Children.Add(Page.Group("Access", access.ToArray()));

        var security = new List<Control>
        {
            Page.SwitchAsync("WebUiHttps", "HTTPS",
                "Encrypts the connection. Browsers warn once because the certificate is self-signed; accept it after checking the fingerprint.",
                WebUiIcons.Lock, () => service.Https, () => Change(() => service.SetHttpsAsync(!service.Https)))
        };
        security[0].MinHeight = 80;
        if (service.Https)
        {
            var fingerprint = new SelectableTextBlock
            {
                Name = "WebUiSha256", Text = service.Fingerprint, FontSize = 14, LineHeight = 20,
                TextWrapping = TextWrapping.Wrap, FontFamily = AgoraFontCollection.Code
            };
            security.Add(Fields.Row("WebUiFingerprint", WebUiIcons.Fingerprint, "SHA-256 Fingerprint",
                new StackPanel { Spacing = 8, Children =
                {
                    WebUiDescription("Compare this with the fingerprint your browser shows before you accept the certificate."), fingerprint
                } }, 4));
            const string title = "Regenerate Certificate";
            const string message = "Creates a new certificate. Every browser has to accept it again.";
            security.Add(Page.Row("WebUiRegenerate", Get(title), Get(message), RoundedIcons.Refresh, async () =>
            {
                if (!Current()) return;
                var dialog = new MaterialPageDialog(Get(title), surface.ReducedMotion);
                var cancel = MaterialControls.DialogAction("Cancel", "CancelWebUiRegenerate");
                var confirm = MaterialControls.DialogAction("Regenerate", "ConfirmWebUiRegenerate");
                cancel.Click += (_, _) => dialog.Dismiss();
                confirm.Click += (_, _) => dialog.Dismiss("ok");
                dialog.Section.Children.Add(WebUiDescription(message));
                dialog.Footer.Children.Add(cancel);
                dialog.Footer.Children.Add(confirm);
                dialog.Section.Children.Add(dialog.Footer);
                if (await surface.ShowAsync(dialog, cancel) == "ok") await Change(service.RegenerateCertificateAsync);
            }));
            if (service.Fingerprint is null) _ = ShowFingerprintAsync();
            async Task ShowFingerprintAsync()
            {
                try { await service.LoadCertificateAsync(); if (Current()) fingerprint.Text = service.Fingerprint; }
                catch (Exception e) { if (Current()) surface.Notice(Get(e.Message)); }
            }
        }
        page.Body.Children.Add(Page.Group("Security", security.ToArray()));
    }

    private static TextBlock WebUiDescription(string label, bool error = false)
    {
        var text = new TextBlock { Text = Get(label), FontSize = error ? 12 : 14, LineHeight = error ? 16 : 20,
            LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(error ? "Error" : "Muted"));
        return text;
    }

    private async Task<string?> WebUiPasswordAsync(string title)
    {
        var dialog = new MaterialPageDialog(title, surface.ReducedMotion);
        var password = Fields.Input("WebUiPasswordNew");
        var repeat = Fields.Input("WebUiPasswordRepeat");
        password.MaxLength = repeat.MaxLength = 512;
        var first = Fields.Outlined(password, Get("New password"), true);
        var second = Fields.Outlined(repeat, Get("Confirm password"), true);
        second.Margin = new Thickness(0, 8, 0, 0);
        var length = WebUiDescription(Get("Use at least %1$d characters.").Replace("%1$d", "8"), true);
        var mismatch = WebUiDescription("The passwords do not match.", true);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelWebUiPassword");
        var save = MaterialControls.DialogAction("Save", "SaveWebUiPassword");
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => dialog.Dismiss("save");
        void Validate()
        {
            int size = password.Text?.Length ?? 0;
            length.IsVisible = size is > 0 and < 8;
            mismatch.IsVisible = !string.IsNullOrEmpty(repeat.Text) && password.Text != repeat.Text;
            first.SetError(length.IsVisible);
            second.SetError(mismatch.IsVisible);
            save.IsEnabled = size >= 8 && repeat.Text == password.Text;
        }
        password.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        Validate();
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(new StackPanel { Spacing = 4, Children = { first, length, second, mismatch } });
        dialog.Section.Children.Add(dialog.Footer);
        return await surface.ShowAsync(dialog, password) == "save" ? password.Text : null;
    }
}
