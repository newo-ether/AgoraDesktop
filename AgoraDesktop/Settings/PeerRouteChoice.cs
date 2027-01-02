using System;
using Avalonia.Controls;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class PeerRouteChoice
{
    internal string? Draft { get; set; }
    internal bool Tailcat { get; private set; }

    internal TextBox Address(string saved, Func<string> firstLan, Func<bool> current)
    {
        var field = MaterialFields.Input("PeerAddress", Draft ?? (string.IsNullOrEmpty(saved)
            ? firstLan() : saved));
        field.MaxLength = 15;
        field.TextChanged += (_, _) => { if (current()) Draft = field.Text; };
        return field;
    }

    internal Control Selector(ISettingsSurface host, Func<bool> current, Action render)
    {
        var modes = new DesktopPillTabs([Get("Local Network"), "Tailcat"], "PeerRoute", host.ReducedMotion, i =>
        {
            if (!current() || Tailcat == (i == 1)) return;
            Tailcat = i == 1;
            render();
        });
        modes.Select(Tailcat ? 1 : 0, false);
        return MaterialFields.Row("PeerTransport", ShellDeviceIcons.SwapHoriz, Get("Connection Method"), modes, 10);
    }
}
