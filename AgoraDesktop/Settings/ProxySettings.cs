using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.MaterialFields;
using static AgoraDesktop.UiText;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class ProxySettings(IProxySettings settings, ISettingsSurface surface, Page page)
{
    public void Render()
    {
        var current = settings.ReadProxySettings();
        string[] types = ["http", "https", "socks5"];
        if (!types.Contains(current.Type)) current = current with { Type = "http" };
        bool Apply(DesktopProxySettings next)
        {
            if (!surface.IsCurrent(page)) return false;
            if (next == current) return true;
            try
            {
                settings.ConfigureProxy(next);
                current = next;
                return true;
            }
            catch (Exception error) { surface.Notice(error.Message); return false; }
        }
        Action? refresh = null;
        var enabled = Page.Switch("ProxyEnabled", "Enable Proxy", "Route all app network traffic through the proxy",
            ProxyIcons.Lan, () => current.Enabled, () =>
            {
                if (Apply(current with { Enabled = !current.Enabled })) refresh?.Invoke();
            });
        enabled.MinHeight = 80;
        enabled.VerticalContentAlignment = VerticalAlignment.Center;
        var group = Page.Group("Proxy", enabled);
        page.Body.Children.Add(group);

        void RenderFields()
        {
            while (group.Children.Count > 2) group.Children.RemoveAt(2);
            while (page.Body.Children.Count > 1) page.Body.Children.RemoveAt(1);
            enabled.CornerRadius = new CornerRadius(24);
            if (!current.Enabled) return;
            enabled.CornerRadius = new CornerRadius(24, 24, 5, 5);

            var host = Input("ProxyHost", current.Host, "127.0.0.1");
            var port = Input("ProxyPort", current.Port, "7890");
            var username = Input("ProxyUsername", current.Username);
            var password = Input("ProxyPassword");
            password.IsUndoEnabled = false;
            bool refreshing = false;
            void ReloadPassword()
            {
                refreshing = true;
                try
                {
                    password.Text = settings.ReadProxyPassword(current);
                }
                catch (Exception error) { password.Text = ""; surface.Notice(error.Message); }
                finally { refreshing = false; }
            }
            ReloadPassword();
            password.TextChanging += (_, _) =>
            {
                if (refreshing || !current.Enabled || !password.IsLoaded || !surface.IsCurrent(page)) return;
                try { settings.SaveProxyPassword(current, password.Text ?? ""); }
                catch (Exception error) { surface.Notice(error.Message); }
            };

            DesktopPillTabs? tabs = null;
            tabs = new DesktopPillTabs(["HTTP", "HTTPS", "SOCKS5"], "ProxyType", surface.ReducedMotion, index =>
            {
                if (!current.Enabled || !host.IsLoaded || types[index] == current.Type || !Apply(current with { Type = types[index] })) return;
                tabs!.Select(index);
                ReloadPassword();
            });
            tabs.Select(Array.IndexOf(types, current.Type), false);
            var type = (Border)Row("ProxyType", ProxyIcons.Lan, "Type", tabs, 10);
            var server = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*"), ColumnSpacing = 12 };
            var portField = LabeledInput("Port", port);
            Grid.SetColumn(portField, 1);
            server.Children.Add(LabeledInput("Host", host));
            server.Children.Add(portField);
            var endpoint = FieldGroup("ProxyEndpoint", RoundedIcons.Dns, server);
            var credentials = FieldGroup("ProxyCredentials", RoundedIcons.Person, new StackPanel
            {
                Spacing = 16, Children = { LabeledInput("Username (optional)", username), LabeledInput("Password (optional)", password, true) }
            });
            foreach (var row in new[] { type, endpoint, credentials })
            {
                row.Margin = new Thickness(0, 2, 0, 0);
                row.CornerRadius = row == credentials ? new CornerRadius(5, 5, 24, 24) : new CornerRadius(5);
                group.Children.Add(row);
            }
            void EndpointChanged()
            {
                if (!current.Enabled || refreshing || !host.IsLoaded || !surface.IsCurrent(page)) return;
                string digits = new((port.Text ?? "").Where(char.IsAsciiDigit).ToArray());
                if (digits != port.Text) port.Text = digits;
                var next = current with { Host = host.Text ?? "", Port = digits, Username = username.Text ?? "" };
                if (next != current && Apply(next)) ReloadPassword();
            }
            foreach (var input in new[] { host, port, username }) input.TextChanging += (_, _) => EndpointChanged();

            var bypass = Input("ProxyBypass", current.Bypass);
            bypass.MaxHeight = double.PositiveInfinity;
            bypass.Padding = new Thickness(15);
            bypass.VerticalContentAlignment = VerticalAlignment.Top;
            bypass.AcceptsReturn = true;
            bypass.TextWrapping = TextWrapping.Wrap;
            bypass.TextChanging += (_, _) =>
            {
                if (current.Enabled && bypass.IsLoaded) Apply(current with { Bypass = bypass.Text ?? "" });
            };
            var rules = LabeledInput("Bypass List", bypass);
            var description = new TextBlock { Text = Get("Hosts and CIDR ranges that connect directly, one per line"),
                FontSize = 13, LineHeight = 18, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -4, 0, 0) };
            description.Bind(TextBlock.ForegroundProperty, description.GetResourceObservable("Muted"));
            rules.Children.Insert(1, description);
            page.Body.Children.Add(Page.Group("Bypass List", FieldGroup("ProxyBypassRow", ProxyIcons.AltRoute, rules)));
        }
        refresh = RenderFields;
        RenderFields();
    }
}
