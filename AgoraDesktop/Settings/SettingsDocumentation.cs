using System;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class SettingsDocumentation(DesktopSettingsStore preferences, ISettingsSurface surface)
{
    public bool Enabled() =>
        !preferences.Read().Element.TryGetProperty("showDocumentationFab", out var field) ||
        field.ValueKind != System.Text.Json.JsonValueKind.False;

    public void Attach(Page page, string? path)
    {
        if (path is null || !Enabled()) return;
        var button = new MaterialActionFab(RoundedIcons.MenuBook, () => surface.ReducedMotion) { Name = "SettingsDocumentationFab" };
        button.SetLabel(Get("Documentation"), false);
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!surface.IsCurrent(page) || TopLevel.GetTopLevel(button)?.Launcher is not { } launcher) return;
            var uri = new Uri($"https://newo-ether.github.io/Agora/{UiText.DocumentationPrefix}{path}/");
            try { if (!await launcher.LaunchUriAsync(uri) && surface.IsCurrent(page)) surface.Notice(uri.ToString()); }
            catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
        };
        page.Children.Add(new Border
        {
            Child = button, Height = 56, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 16)
        });
        var pad = page.Body.Margin;
        page.Body.Margin = new Thickness(pad.Left, pad.Top, pad.Right, pad.Bottom + 80);
    }
}
