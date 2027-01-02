using Avalonia.Controls;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal static class RouteInformation
{
    internal static Control Card(bool sync = false) => Page.Group("Connection Method",
        Page.Information("RouteNetwork", sync ? Get("IP / Domain") : "IP / URL",
            Get(sync ? "TCP only. Use the local IP unless the phone needs a different IP or domain. Default port 39453. Examples: host.example:443 or [2001:db8::1]:39453." :
                "Use a reachable device IP or service URL on a LAN, the internet or an existing private network."), ProxyIcons.Lan),
        Page.Information("RouteTunnel", "Tailcat", Get("Enable on both devices to connect across networks without a public IP or port forwarding. Tailcat tries a direct link, then an encrypted relay if needed. Keep the address secret. It contains credentials."), RoundedIcons.Link));
}
