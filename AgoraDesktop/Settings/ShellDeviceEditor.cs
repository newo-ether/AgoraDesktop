using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;
using static AgoraDesktop.ShellGuide;
using static AgoraDesktop.ShellDeviceFields;
using static AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class ShellDeviceEditor(ShellDeviceEdit edit, IToolSettingsHost surface)
{
    private Func<Action, bool>? _shellEditorGuard;
    private Action? release;
    public void Close() => release?.Invoke();
    public bool GuardNavigation(Action leave) => _shellEditorGuard?.Invoke(leave) == true;

    private static MaterialButton VerifyButton(Control icon)
    {
        var verify = new MaterialButton { Name = "VerifySshKey", Height = 40, CornerRadius = new CornerRadius(20),
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(16, 12), BorderThickness = new Thickness(1),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { icon, new TextBlock { Text = Get("Verify & Pin Host Key"), FontSize = 14,
                    FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center } } } };
        verify.Bind(Button.ForegroundProperty, verify.GetResourceObservable("Primary"));
        verify.Bind(Button.BorderBrushProperty, verify.GetResourceObservable("Outline"));
        return verify;
    }

    public void Open(bool enableOnSave)
    {
        var original = edit.Source?.Conch;
        var ssh = edit.Source?.Ssh;
        var controls = new ShellDeviceFields(surface);
        bool adding = original is null && ssh is null;
        string id = edit.Id;
        bool useSsh = ssh is not null;
        bool enabled = enableOnSave || original?.Enabled == true || ssh?.Enabled == true;
        bool privateMode = edit.Source?.UsesPrivateKey == true;
        bool originalMode = privateMode;
        bool saving = false, importing = false, verifying = false, asking = false;
        int revision = 0;
        string pin = ssh?.HostKey ?? "";
        ShellImportedKey? imported = null;
        CancellationTokenSource? probe = null;
        Page? guide = null;
        var editor = new Page(original?.Name ?? ssh?.Name ?? Get("Add Device"), () => surface.ReturnToCategory("shell"), () => surface.ReducedMotion);
        bool Owns() => surface.IsCurrent(editor) && _shellEditorGuard is not null;
        var name = Input("DeviceName", original?.Name ?? ssh?.Name, Get("My Server"));
        var description = Input("DeviceDescription", original?.Description ?? ssh?.Description, Get("Build server in the office"));
        bool tunnel = original?.Tunnel != null;
        var route = Input("DeviceTailcat", original?.Tunnel, "tc…");
        var url = Input("DeviceUrl", tunnel ? "" : original?.Endpoint.ToString(), "http://192.168.1.100:14216");
        var savedKey = original is null ? null : edit.ReadCredential();
        var key = Input("DeviceKey", savedKey);
        var host = Input("SshHost", ssh?.Host, "192.168.1.100");
        var port = Input("SshPort", (ssh?.Port ?? 22).ToString());
        var user = Input("SshUsername", ssh?.Username, "root");
        var savedPassword = ssh is null ? null : edit.ReadCredential();
        var password = Input("SshPassword", savedPassword);
        var passphrase = Input("SshPassphrase");
        static string Value(TextBox field) => field.Text?.Trim() ?? "";
        int Port() => int.TryParse(port.Text, out int number) && number is > 0 and <= 65535 ? number : 0;
        string Username() => Value(user) is { Length: > 0 } value ? value : "root";
        var fields = new[] { name, description, url, route, key, host, port, user, password, passphrase };
        var opening = fields.Select(input => input.Text).ToArray();
        bool Dirty() => tunnel != (original?.Tunnel != null) || importing || imported is not null || useSsh != (ssh is not null) ||
            privateMode != originalMode ||
            pin != (ssh?.HostKey ?? "") || !fields.Select(input => input.Text).SequenceEqual(opening);

        void Release()
        {
            release = null;
            _shellEditorGuard = null;
            probe?.Cancel();
        }
        async Task DiscardAsync(Action leave)
        {
            var current = guide != null && surface.IsCurrent(guide) ? guide : editor;
            asking = true;
            try
            {
                if (await surface.ConfirmAsync("Unsaved changes", Get("You have unsaved changes. Discard them?"), "Discard", cancel: "Keep editing")
                    && surface.IsCurrent(current) && !saving)
                {
                    Release();
                    leave();
                }
            }
            finally { asking = false; }
        }
        release = Release;
        _shellEditorGuard = leave =>
        {
            if (asking || saving) return true;
            if ((surface.IsCurrent(editor) || guide is not null && surface.IsCurrent(guide)) && Dirty())
            {
                _ = DiscardAsync(leave);
                return true;
            }
            Release();
            return false;
        };

        var saveIcon = controls.DeviceActionIcon(RoundedIcons.Save, 24, "Muted");
        var save = MaterialControls.IconButton("SettingsEditorSave", Get("Save"), saveIcon.Content, 48);
        editor.HeaderActions.Children.Add(save);
        var guideEntry = Page.Row("ConchGuideEntry", Get(ConchGuideHeading), Get(ConchGuideSummary), ShellDeviceIcons.HelpOutline,
            () => { if (Owns() && !saving && !importing && !verifying) guide = OpenConchGuide(editor, surface); });
        if (adding) editor.Body.Children.Add(Page.Group("Help", guideEntry));

        Action<int>? chooseType = null, chooseMode = null;
        Func<Task>? pickKey = null;
        var types = new DesktopPillTabs(["Conch", "SSH"], "DeviceType", surface.ReducedMotion, i => chooseType?.Invoke(i));
        types.Select(useSsh ? 1 : 0, false);
        var typeRow = Row("DeviceProtocol", ShellDeviceIcons.SwapHoriz, "Type", types, 10);
        var nameField = LabeledInput("Name", name);
        var nameError = ShellError();
        nameError.Text = Get("Name already exists or is invalid");
        nameField.Children.Add(nameError);
        var identity = FieldGroup("DeviceIdentity", RoundedIcons.Label, new StackPanel
            { Spacing = 12, Children = { nameField, LabeledInput("Description", description) } });
        var endpoint = DeviceEndpoint(host, port);
        var destination = new ConchEndpointField(surface, url, route, tunnel, () => Owns() && !saving,
            selected => { tunnel = selected; key.Text = ""; });
        var endpointUrl = FieldGroup("DeviceEndpoint", RoundedIcons.Link, destination.Content);
        var connection = Page.Group("Connection", typeRow, identity, endpointUrl);
        var explanation = RouteInformation.Card();
        editor.Body.Children.Add(explanation);
        editor.Body.Children.Add(connection);

        var conchAuth = Page.Group("Authentication", FieldGroup("DeviceKeyField", RoundedIcons.Key, LabeledInput("API Key", key, true)));
        var modes = new DesktopPillTabs([Get("Password"), Get("Private Key")], "DeviceAuth", surface.ReducedMotion, i => chooseMode?.Invoke(i));
        modes.Select(privateMode ? 1 : 0, false);
        var method = new StackPanel { Spacing = 10, Children = { FieldHeading("Authentication method"), modes } };
        var authType = FieldGroup("DeviceAuthentication", RoundedIcons.Key, new StackPanel
            { Spacing = 12, Children = { LabeledInput("Username", user), method } });
        var authPassword = FieldGroup("DevicePassword", ShellDeviceIcons.Password, LabeledInput("Password", password, true));
        var authPassphrase = FieldGroup("DevicePassphrase", ShellDeviceIcons.Password, LabeledInput("Key passphrase", passphrase, true));
        var sshAuth = Page.Group("Authentication", authType, authPassword);
        var importIcon = controls.DeviceActionIcon(ShellDeviceIcons.UploadFile, 24, "Primary");
        var import = Page.Row("ImportPrivateKey", Get("Import Private Key"), Get("Import an SSH private key up to 256 KiB."),
            ShellDeviceIcons.UploadFile, async () => { if (pickKey is not null) await pickKey(); });
        var importLayout = (Grid)import.Content!;
        importLayout.Children[0] = importIcon.Content;
        var importDescription = (TextBlock)((StackPanel)importLayout.Children[1]).Children[1];
        editor.Body.Children.Add(conchAuth);
        editor.Body.Children.Add(sshAuth);

        var error = ShellError();
        var errorRow = FieldGroup("DeviceAuthError", RoundedIcons.Key, error);
        var verifyError = ShellError();
        verifyError.Margin = new Thickness(16, 0);
        var verifyIcon = controls.DeviceActionIcon(ShellDeviceIcons.Shield, 18, "Primary");
        var verify = VerifyButton(verifyIcon.Content);
        var keyPanel = new StackPanel();
        var keyCard = new Border { Child = keyPanel };
        keyCard.Bind(Border.BackgroundProperty, keyCard.GetResourceObservable("Tonal1"));
        var pinGroup = Page.Group("Host Key", keyCard);
        editor.Body.Children.Add(pinGroup);

        void DrawPin()
        {
            keyPanel.Children.Clear();
            bool pinned = pin.Length > 0;
            var delete = MaterialControls.IconButton("RemovePinnedKey", Get("Remove Pinned Key"),
                new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(RoundedIcons.Delete) }, 48);
            delete.Bind(Button.ForegroundProperty, delete.GetResourceObservable("Error"));
            delete.Click += (_, _) =>
            {
                if (!Owns() || saving) return;
                pin = "";
                if (password.Text == savedPassword) password.Text = "";
                Changed();
                DrawPin();
            };
            var state = Page.Row("SshFingerprint", Get("Host Key"),
                pinned ? Get("Host key pinned") + "\n" + pin : Get("Host key not pinned; vulnerable to interception"),
                pinned ? RoundedIcons.VerifiedUser : ShellDeviceIcons.GppMaybe, () => { }, pinned ? delete : null, tonal: false);
            var layout = (Grid)state.Content!;
            if (!pinned)
            {
                var summary = ((StackPanel)layout.Children[1]).Children[1];
                summary.Bind(TextBlock.ForegroundProperty, summary.GetResourceObservable("Error"));
                layout.Children[0].Bind(MaterialIcon.ForegroundProperty, layout.Children[0].GetResourceObservable("Error"));
            }
            layout.Margin = state.Padding;
            state.Content = null;
            keyPanel.Children.Add(layout);
            keyPanel.Children.Add(verifyError);
            keyPanel.Children.Add(verify);
        }

        bool SameSshTarget() => ssh is not null && ssh.Host == Value(host) && ssh.Port == Port()
            && ssh.Username == Username() && ssh.HostKey == pin;
        bool CanKeepKey() => originalMode && SameSshTarget();
        bool NameAvailable() => edit.NameAvailable(Value(name));
        void Refresh()
        {
            bool available = NameAvailable();
            bool validKey = !useSsh || !privateMode || imported is not null || CanKeepKey();
            bool free = !saving && !importing && !verifying;
            nameError.IsVisible = Value(name).Length > 0 && !available;
            ((MaterialOutlinedField)nameField.Children[1]).SetError(nameError.IsVisible);
            save.IsEnabled = free && available && validKey;
            guideEntry.IsEnabled = free;
            verify.IsEnabled = free && validKey && Value(host).Length > 0;
            importDescription.Text = imported is { } file ? $"{file.Name} · {file.Bytes / 1024d:0.#} KiB"
                : CanKeepKey() ? "••••••••" : Get("Import an SSH private key up to 256 KiB.");
        }
        void ArrangeAuth()
        {
            var group = useSsh ? sshAuth : conchAuth;
            while (group.Children.Count > 2) group.Children.RemoveAt(group.Children.Count - 1);
            if (useSsh)
            {
                group.Children.Add(privateMode ? import : authPassword);
                if (privateMode && imported?.Encrypted == true) group.Children.Add(authPassphrase);
            }
            if (error.IsVisible) group.Children.Add(errorRow);
            for (int i = 1; i < group.Children.Count; i++)
            {
                double top = i == 1 ? 24 : 5, bottom = i == group.Children.Count - 1 ? 24 : 5;
                var row = group.Children[i];
                row.Margin = new Thickness(0, i == 1 ? 0 : 2, 0, 0);
                var radius = new CornerRadius(top, top, bottom, bottom);
                if (row is Border border) border.CornerRadius = radius;
                if (row is Button button) button.CornerRadius = radius;
            }
        }
        void Changed()
        {
            revision++;
            probe?.Cancel();
            verifyError.IsVisible = false;
            if (error.IsVisible)
            {
                error.IsVisible = false;
                (errorRow.Parent as StackPanel)?.Children.Remove(errorRow);
                ArrangeAuth();
            }
            Refresh();
        }
        void ChangeProtocol()
        {
            var current = useSsh ? endpoint : endpointUrl;
            current.Margin = new Thickness(0, 2, 0, 0);
            ((Border)current).CornerRadius = new CornerRadius(5, 5, 24, 24);
            if (connection.Children[^1] != current) connection.Children[^1] = current;
            explanation.IsVisible = !useSsh;
            conchAuth.IsVisible = !useSsh;
            sshAuth.IsVisible = pinGroup.IsVisible = useSsh;
            Changed();
            DrawPin();
            ArrangeAuth();
        }

        async Task ImportAsync()
        {
            if (!Owns() || saving || importing || !privateMode) return;
            importing = true;
            importIcon.Busy(true);
            Changed();
            try
            {
                var file = await controls.ImportSshPrivateKeyAsync(editor);
                if (Owns() && file is not null)
                {
                    imported = file;
                    passphrase.Text = "";
                    Changed();
                }
            }
            catch (Exception e)
            {
                if (!Owns()) return;
                error.Text = e is InvalidDataException ? e.Message : Get("Could not read private key");
                error.IsVisible = true;
            }
            finally
            {
                importing = false;
                if (Owns()) { importIcon.Busy(false); ArrangeAuth(); Refresh(); }
            }
        }
        async Task<bool> VerifyAsync()
        {
            if (!Owns() || !useSsh || verifying || importing) return false;
            int attempt = revision;
            verifying = true;
            verifyIcon.Busy(true);
            verifyError.IsVisible = false;
            Refresh();
            using var cancellation = probe = new CancellationTokenSource();
            try
            {
                string address = Value(host);
                int number = Port();
                if (number == 0) throw new ArgumentException(Get("Enter a valid port."));
                edit.CheckCurrent();
                string fingerprint = await DesktopRuntime.ProbeSshFingerprintAsync(address, number, cancellation.Token);
                edit.CheckCurrent();
                if (!Owns() || revision != attempt || !await controls.ConfirmFingerprintAsync(address, number, fingerprint) ||
                    !Owns() || revision != attempt) return false;
                if (pin != fingerprint && password.Text == savedPassword) password.Text = "";
                pin = fingerprint;
                DrawPin();
                return true;
            }
            catch (Exception e)
            {
                if (Owns() && revision == attempt)
                {
                    verifyError.Text = Get("Could not reach host: %1$s").Replace("%1$s", e.Message);
                    verifyError.IsVisible = true;
                    verifyError.BringIntoView();
                }
                return false;
            }
            finally
            {
                probe = null;
                verifying = false;
                if (Owns()) { verifyIcon.Busy(false); Refresh(); }
            }
        }

        async Task SaveAsync()
        {
            if (!Owns() || !save.IsEnabled || saving || !NameAvailable()) return;
            int request = revision;
            saving = true;
            saveIcon.Busy(true);
            Refresh();
            try
            {
                edit.CheckCurrent();
                if (useSsh && privateMode && imported is { } file)
                {
                    string phrase = passphrase.Text ?? "";
                    try { await Task.Run(() => CheckShellKey(file.Pem, phrase)); }
                    catch (Exception) { throw new InvalidDataException(Get("Incorrect key passphrase")); }
                }
                if (request != revision || !Owns()) return;
                if (useSsh && enabled && pin.Length == 0 && !await VerifyAsync()) return;
                if (request != revision || !Owns()) return;
                if (useSsh)
                {
                    if (Port() == 0) throw new ArgumentException(Get("Enter a valid port."));
                    if (!privateMode && string.IsNullOrEmpty(password.Text) && enabled)
                        throw new ArgumentException(Get("Credentials required"));
                    edit.SaveSsh(new(id, Value(name), Value(host), Port(), Username(), pin, enabled, Value(description)),
                        privateMode || ((password.Text ?? "") == (savedPassword ?? "") && SameSshTarget()) ? null : password.Text ?? "",
                        privateMode ? imported?.Pem : null, privateMode ? passphrase.Text : null);
                }
                else
                {
                    var server = destination.Server(id, Value(name), enabled, Value(description), Value(key));
                    edit.SaveConch(server, Value(key) == (savedKey ?? "") && original?.Endpoint == server.Endpoint ? null : Value(key));
                }
                Release();
                surface.ToolsChanged();
                surface.ReturnToCategory("shell");
            }
            catch (Exception e)
            {
                if (!Owns() || revision != request) return;
                error.Text = Get(e.Message);
                error.IsVisible = true;
                ArrangeAuth();
                error.BringIntoView();
            }
            finally
            {
                saving = false;
                if (Owns()) { saveIcon.Busy(false); Refresh(); }
            }
        }

        destination.Changed = Changed;
        pickKey = ImportAsync;
        chooseType = index =>
        {
            if (!Owns() || saving || importing || useSsh == (index == 1)) return;
            useSsh = index == 1;
            types.Select(index);
            privateMode = false;
            modes.Select(0, false);
            imported = null;
            pin = "";
            host.Text = user.Text = url.Text = route.Text = key.Text = password.Text = passphrase.Text = "";
            port.Text = "22";
            ChangeProtocol();
        };
        chooseMode = index =>
        {
            if (!Owns() || saving || importing || privateMode == (index == 1)) return;
            privateMode = index == 1;
            modes.Select(index);
            imported = null;
            password.Text = passphrase.Text = "";
            Changed();
            ArrangeAuth();
        };

        foreach (var field in fields)
        {
            field.TextChanging += (_, _) =>
            {
                if (!Owns()) return;
                if (field == port && port.Text is { } number && number.Any(c => !char.IsAsciiDigit(c)))
                    port.Text = new string(number.Where(char.IsAsciiDigit).ToArray());
                // An unchanged saved secret belongs only to its original destination.
                if ((field == url || field == route) && key.Text == savedKey) key.Text = "";
                if ((field == host || field == port || field == user) && password.Text == savedPassword)
                    password.Text = "";
                if ((field == host || field == port) && pin.Length != 0)
                {
                    pin = "";
                    DrawPin();
                }
                Changed();
            };
        }
        verify.Click += async (_, _) => await VerifyAsync();
        save.Click += async (_, _) => await SaveAsync();
        ChangeProtocol();
        surface.ShowEditor(editor, "shell");
    }
}
