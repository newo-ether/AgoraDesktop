using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution.FiloManagement;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class FiloPairingPresentation
{
    public static async Task ShowAsync(ISettingsSurface surface, FiloPairing pairing, CancellationToken cancel)
    {
        var addresses = FiloDeviceCode.Addresses(pairing, PairingVisuals.LocalAddresses());
        IPAddress? address = addresses.FirstOrDefault();
        var dialog = new FiloSettingsDialog(Get("Pair Device"), surface.ReducedMotion, 540);
        bool manual = address == null;
        bool cleared = false;
        Action? closeMenu = null;
        var guide = FiloSettingsDialog.Description("");
        var qr = new Border { Name = "FiloQr", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8) };
        var key = new SelectableTextBlock
        {
            Name = "FiloToken", Text = "", TextWrapping = TextWrapping.Wrap,
            FontSize = 16, LineHeight = 24, Margin = new Thickness(0, 6, 0, 12)
        };
        AutomationProperties.SetName(key, Get("Access token"));
        var endpoint = FiloSettingsDialog.Description("");
        endpoint.Name = "FiloEndpoint";
        endpoint.FontWeight = FontWeight.Medium;
        endpoint.Margin = new Thickness(0, 8);
        var addressRow = new Grid { ColumnDefinitions = new("*,Auto") };
        var change = MaterialControls.DialogAction("Manual Entry", "FiloPairMode");
        addressRow.Children.Add(endpoint);
        if (addresses.Length > 1)
        {
            var select = MaterialControls.IconButton("FiloChooseAddress", Get("Change Address"),
                SettingsControls.Glyph(RoundedIcons.KeyboardArrowDown, 24), 40);
            ToolTip.SetTip(select, Get("Change Address"));
            select.Click += (_, _) => closeMenu = surface.ShowMenu(select, addresses.Select((ip, i) =>
                new MaterialMenuItem("FiloAddress" + i, ip.ToString(), ProxyIcons.Lan, () =>
                {
                    if (cleared || cancel.IsCancellationRequested) return;
                    address = ip;
                    Render();
                }, Selected: ip.Equals(address))).ToArray());
            Grid.SetColumn(select, 1);
            addressRow.Children.Add(select);
        }
        var warning = FiloSettingsDialog.Description(Get("Keep this code private. It hides after one minute, but the access token remains valid."));
        warning.Bind(TextBlock.ForegroundProperty, warning.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(guide);
        dialog.Section.Children.Add(addressRow);
        dialog.Section.Children.Add(qr);
        dialog.Section.Children.Add(key);
        dialog.Section.Children.Add(warning);
        change.IsVisible = address != null;
        change.Click += (_, _) => { manual = !manual; Render(); };
        var close = MaterialControls.DialogAction("Close", "CloseFiloPairing");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(change);
        dialog.Footer.Children.Add(close);

        void Render()
        {
            if (cleared) return;
            guide.Text = address == null
                ? Get("No address is available for scanning. Enter a reachable service URL on your phone.")
                : manual ? Get("Enter the service URL and access token on your phone.")
                : UiText.Format("On your phone, open %1$s → %2$s → %3$s.",
                    Get("Remote"), Get("Add Device"), Get("Scan QR Code"));
            endpoint.Text = address == null ? UiText.Detail(Get("Port"), pairing.Port)
                : "http://" + new IPEndPoint(address, pairing.Port);
            string label = Get(manual ? "QR Code" : "Manual Entry");
            ((TextBlock)change.Content!).Text = label;
            AutomationProperties.SetName(change, label);
            qr.Child = null;
            qr.IsVisible = !manual;
            key.Text = manual ? pairing.Token : "";
            key.IsVisible = manual;
            if (manual || address == null) return;
            var image = PairingVisuals.InvitationQr(FiloDeviceCode.Encode(pairing, address, Environment.MachineName));
            image.HorizontalAlignment = HorizontalAlignment.Center;
            qr.Child = image;
        }

        void Clear()
        {
            if (cleared) return;
            cleared = true;
            key.Text = "";
            qr.Child = null;
            closeMenu?.Invoke();
        }
        void Hide(object? sender, EventArgs args)
        {
            Clear();
            dialog.Dismiss();
        }
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Window? owner = null;
        try
        {
            var modal = surface.ShowAsync(dialog, close);
            if (modal.IsCompleted) { await modal; return; }
            owner = TopLevel.GetTopLevel(dialog) as Window;
            if (owner != null) owner.Deactivated += Hide;
            Render();
            var expiry = Task.Delay(TimeSpan.FromMinutes(1), timer.Token);
            if (await Task.WhenAny(modal, expiry) != modal) Hide(null, EventArgs.Empty);
            await modal;
        }
        finally
        {
            if (owner != null) owner.Deactivated -= Hide;
            timer.Cancel();
            Clear();
        }
    }
}
