using System;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal static class MaterialModelChoice
{
    internal static MaterialRadioButton Radio(DesktopModelNames names, string name, string? id, bool active, string fallback = "") =>
        Configure(new MaterialRadioButton { GroupName = "ModelOptions" }, names, name, id, active, fallback);

    internal static MaterialCheckBox Check(DesktopModelNames names, string name, string id, bool active, bool reduced) =>
        Configure(new MaterialCheckBox(reduced: reduced), names, name, id, active, "");

    private static T Configure<T>(T choice, DesktopModelNames names, string name, string? id, bool active, string fallback)
        where T : ToggleButton
    {
        string title = fallback;
        string? provider = null;
        if (DesktopModelReference.TryParse(id ?? "", out var model))
        {
            title = names.Alias(model);
            provider = names.ProviderName(model.Provider);
        }
        choice.Name = name;
        choice.Tag = id;
        choice.HorizontalAlignment = HorizontalAlignment.Stretch;
        choice.Padding = new Thickness(12);
        choice.MinHeight = provider is null ? 48 : 64;
        choice.IsChecked = active;
        var labels = Labels(title, provider, active);
        choice.Content = labels;
        var caption = (TextBlock)labels.Children[0];
        choice.IsCheckedChanged += (_, _) => caption.FontWeight = choice.IsChecked == true ? FontWeight.Bold : FontWeight.Normal;
        AutomationProperties.SetName(choice, provider is null ? title : $"{title}, {provider}");
        return choice;
    }

    internal static Button AddList(MaterialPageDialog dialog, Control options, string cancelName, Button? accept = null)
    {
        var viewport = new ScrollViewer { Content = options, MaxHeight = 480, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        dialog.Section.Children.Add(viewport);
        var cancel = dialog.AddActions(cancelName, accept);
        // Reserve the actual header, footer and optional filter or preference rows.
        void Resize()
        {
            double remaining = dialog.Bounds.Height - 48 - dialog.Section.Margin.Top - dialog.Section.Margin.Bottom;
            foreach (var child in dialog.Section.Children)
                if (child != viewport) remaining -= child.DesiredSize.Height;
            viewport.MaxHeight = Math.Max(64, remaining);
        }
        dialog.SizeChanged += (_, _) => Resize();
        dialog.Section.SizeChanged += (_, _) => Resize();
        return cancel;
    }

    internal static StackPanel Labels(string title, string? provider, bool active)
    {
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap,
            FontWeight = active ? FontWeight.Bold : FontWeight.Normal });
        if (provider is { Length: > 0 })
        {
            var subtitle = new TextBlock { Name = "ModelProvider", Text = provider, FontSize = 11, LineHeight = 16, LetterSpacing = .4,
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
