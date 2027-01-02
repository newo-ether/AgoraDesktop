using System;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static AgoraDesktop.MaterialFields;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class ConchEndpointField
{
    internal StackPanel Content { get; } = new() { Spacing = 8 };

    internal Action? Changed { get; set; }
    private readonly TextBox ipField, secret;
    private bool tailcat;

    internal ConchServerConfiguration Server(string id, string name, bool enabled, string description, string key)
    {
        if ((enabled || tailcat) && key.Length == 0) throw new ArgumentException(Get("Credentials required"));
        if (tailcat)
        {
            try { return ConchServerConfiguration.ViaTailcat(id, name, secret.Text?.Trim() ?? "", enabled, description); }
            catch (ArgumentException) { throw new ArgumentException(Get("Connection failed")); }
        }
        if (!Uri.TryCreate(ipField.Text?.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException(Get("Connection failed"));
        return new(id, name, uri, enabled, description);
    }

    internal ConchEndpointField(ISettingsSurface surface, TextBox url, TextBox address, bool selected,
        Func<bool> canEdit, Action<bool> change)
    {
        ipField = url;
        secret = address;
        tailcat = selected;
        var ip = LabeledInput("Server URL", url);
        var tc = LabeledInput("Tailcat Address", address, true);
        tc.Children.Add(FiloSettingsDialog.Description(Get("This address contains credentials. Keep it private.")));
        void Add(StackPanel panel, bool tunnel)
        {
            var heading = panel.Children[0];
            panel.Children.RemoveAt(0);
            var button = new MaterialButton
            {
                Name = tunnel ? "SelectTailcatRoute" : "SelectIpRoute",
                Content = (tunnel ? "Tailcat" : "IP / URL") + " ▾",
                Height = 32, CornerRadius = new Avalonia.CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            button.Bind(Button.BackgroundProperty, button.GetResourceObservable("Tonal2"));
            button.Bind(Button.ForegroundProperty, button.GetResourceObservable("Primary"));
            Grid.SetColumn(button, 1);
            panel.Children.Insert(0, new Grid { ColumnDefinitions = new("*,Auto"), Children = { heading, button } });
            panel.IsVisible = selected == tunnel;
            Content.Children.Add(panel);
            button.Click += (_, _) => surface.ShowMenu(button, [
                new MaterialMenuItem("UseIp", "IP / URL", ProxyIcons.Lan, () => Select(false), Selected: !selected),
                new MaterialMenuItem("UseTailcat", "Tailcat", RoundedIcons.Link, () => Select(true), Selected: selected)
            ]);
        }
        void Select(bool value)
        {
            if (!canEdit() || value == selected) return;
            selected = tailcat = value;
            address.PasswordChar = '•';
            tc.IsVisible = value;
            ip.IsVisible = !value;
            change(value);
            Changed?.Invoke();
        }
        Add(ip, false);
        Add(tc, true);
    }
}
