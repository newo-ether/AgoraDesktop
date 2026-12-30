using System;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal static class MaterialModelChoice
{
    internal static StackPanel Labels(DesktopModelNames names, string? id, bool active, string fallback)
    {
        if (id is null || !DesktopModelReference.TryParse(id, out var model))
            return Labels(fallback, null, active);
        return Labels(names.Alias(model), names.ProviderName(model.Provider), active);
    }

    internal static StackPanel Labels(string title, string? provider, bool active)
    {
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap,
            FontWeight = active ? FontWeight.Bold : FontWeight.Normal });
        if (provider is { Length: > 0 })
        {
            var subtitle = new TextBlock { Name = "ModelProvider", Text = provider, FontSize = 12, LineHeight = 16,
                TextWrapping = TextWrapping.Wrap };
            subtitle.Bind(TextBlock.ForegroundProperty, subtitle.GetResourceObservable("Muted"));
            labels.Children.Add(subtitle);
        }
        return labels;
    }

    internal static MaterialMenuItem MenuItem(DesktopModelNames names, string id, string name, Action select, bool? selected = null)
    {
        if (!DesktopModelReference.TryParse(id, out var model)) return new(name, names.Label(id), "", select, Selected: selected);
        return new(name, names.Alias(model), "", select, Selected: selected, SupportingText: _ => names.ProviderName(model.Provider));
    }
}
