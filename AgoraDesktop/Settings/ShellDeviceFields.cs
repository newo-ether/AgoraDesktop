using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;
using static AgoraDesktop.UiText;
using static AgoraDesktop.MaterialFields;

namespace AgoraDesktop;

internal sealed class ShellDeviceFields(ISettingsSurface surface)
{
    public static TextBlock ShellError()
    {
        var text = new TextBlock { IsVisible = false, FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("Error"));
        return text;
    }

    public static Control DeviceEndpoint(TextBox host, TextBox port)
    {
        var hostField = LabeledInput("SSH Host", host);
        var portField = LabeledInput("Port", port);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,96"), ColumnSpacing = 12,
            Children = { hostField, portField } };
        Grid.SetColumn(portField, 1);
        grid.SizeChanged += (_, e) =>
        {
            bool inline = e.NewSize.Width >= 264;
            if (inline == (Grid.GetColumn(portField) == 1)) return;
            grid.ColumnDefinitions = new ColumnDefinitions(inline ? "*,96" : "*");
            grid.RowDefinitions = new RowDefinitions(inline ? "Auto" : "Auto,Auto");
            grid.RowSpacing = grid.ColumnSpacing = 12;
            Grid.SetColumn(portField, inline ? 1 : 0);
            Grid.SetRow(portField, inline ? 0 : 1);
        };
        return FieldGroup("ShellSshEndpoint", RoundedIcons.Dns, grid);
    }

    public (Grid Content, Action<bool> Busy) DeviceActionIcon(string path, double size, string color)
    {
        var icon = new MaterialIcon { Width = size, Height = size, Data = StreamGeometry.Parse(path) };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(color));
        var spinner = new MaterialCircularProgress(size, 2, surface.ReducedMotion) { Opacity = 0 };
        spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
        var slot = new Grid { Width = 24, Height = 24, Children = { icon } };
        if (!surface.ReducedMotion)
        {
            foreach (var child in new Control[] { icon, spinner })
                child.Transitions = new Transitions { new DoubleTransition { Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(250), Easing = MotionClock.Standard } };
        }
        int revision = 0;
        bool busy = false;
        async void Busy(bool value)
        {
            if (value == busy) return;
            busy = value;
            int attempt = ++revision;
            if (value && !slot.Children.Contains(spinner)) slot.Children.Add(spinner);
            spinner.Opacity = value ? 1 : 0;
            icon.Opacity = value ? 0 : 1;
            if (value) return;
            if (!surface.ReducedMotion) await Task.Delay(250);
            if (attempt == revision) slot.Children.Remove(spinner);
        }
        return (slot, Busy);
    }

    public async Task<bool> ConfirmFingerprintAsync(string host, int port, string fingerprint)
    {
        var dialog = new MaterialPageDialog(Get("Verify SSH Host Key"), surface.ReducedMotion);
        var shield = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(ShellDeviceIcons.Shield),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        shield.Bind(MaterialIcon.ForegroundProperty, shield.GetResourceObservable("Primary"));
        ((TextBlock)dialog.Section.Children[0]).TextAlignment = TextAlignment.Center;
        dialog.Section.Children.Insert(0, shield);
        dialog.Section.Children.Add(new TextBlock
        {
            Text = Get("Confirm this fingerprint matches your server before trusting it. Pinning protects against man-in-the-middle attacks."),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap
        });
        var value = new SelectableTextBlock { Text = host + ":" + port + "\n" + fingerprint,
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
        var chip = new Border { Child = value, Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 12, 0, 0) };
        chip.Bind(Border.BackgroundProperty, chip.GetResourceObservable("SurfaceVariant"));
        dialog.Section.Children.Add(chip);
        var cancel = MaterialControls.DialogAction(Get("Cancel"), "CancelFingerprint");
        var confirm = MaterialControls.DialogAction(Get("Trust & Pin"), "ConfirmFingerprint");
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("pin");
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(dialog.Footer);
        return await surface.ShowAsync(dialog, cancel) == "pin";
    }

    public sealed record ShellImportedKey(string Name, string Pem, int Bytes, bool Encrypted);

    public async Task<ShellImportedKey?> ImportSshPrivateKeyAsync(Control owner)
    {
        const int limit = 256 * 1024;
        if (TopLevel.GetTopLevel(owner) is not { } topLevel) return null;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = Get("Import Private Key"), AllowMultiple = false });
        if (files.Count == 0) return null;
        using var file = files[0];
        await using var stream = await file.OpenReadAsync();
        var bytes = new byte[limit + 1];
        int length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length > limit) throw new InvalidDataException(Get("Private key exceeds 256 KiB"));
        string pem = Encoding.UTF8.GetString(bytes, 0, length).TrimStart('\uFEFF');
        bool encrypted = await Task.Run(() => ShellKeyNeedsPassphrase(pem));
        return new(file.Name, pem, length, encrypted);
    }

    private static bool ShellKeyNeedsPassphrase(string pem)
    {
        // SSH.NET attempts PKCS#8 decryption even with a null passphrase. Read the PEM
        // envelope first so an encrypted key reaches the passphrase field.
        if (PemEncoding.TryFind(pem, out var fields) && pem[fields.Label] == "ENCRYPTED PRIVATE KEY") return true;
        try { CheckShellKey(pem, null); return false; }
        catch (SshPassPhraseNullOrEmptyException) { return true; }
        catch (Exception) { throw new InvalidDataException(Get("Invalid or unsupported SSH private key")); }
    }

    public static void CheckShellKey(string pem, string? passphrase)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(pem));
        using var key = new PrivateKeyFile(stream, passphrase);
    }
}
