using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class PairingVisuals
{
    internal static string[] LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderByDescending(adapter => adapter.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(item => item.Address.ToString()).Distinct().ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    internal static Image InvitationQr(string data)
    {
        using var qr = QRCodeGenerator.GenerateQrCode(data, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        using var stream = new MemoryStream(png.GetGraphic(6));
        var bitmap = new Bitmap(stream);
        var image = new Image { Source = bitmap, Width = 264, MaxWidth = 264, Height = 264, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(image, Get("Pair Device"));
        image.DetachedFromVisualTree += (_, _) => bitmap.Dispose();
        return image;
    }
}
