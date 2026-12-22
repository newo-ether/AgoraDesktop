using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Shared by user and assistant rows. The surrounding action strip is taller
// than the capsule, so center the entire surface, not only its contents.
public sealed class WebBranchSelector : Border
{
    public WebBranchSelector(string id, int index, int count, bool enabled, Func<int, Task> select)
    {
        Name = "BranchSelector";
        Height = 24;
        Padding = new Thickness(4, 0);
        CornerRadius = new CornerRadius(12);
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        this.Bind(BackgroundProperty, this.GetResourceObservable("BranchSurface"));

        Button Arrow(bool previous)
        {
            var icon = new WebIcon { Width = 16, Height = 16, Data = StreamGeometry.Parse(MainWindow.RightGeometry),
                RenderTransformOrigin = RelativePoint.Center };
            if (previous) icon.RenderTransform = new RotateTransform(180);
            var button = MaterialControls.IconButton(previous ? "PreviousBranch" : "NextBranch",
                previous ? UiText.Get("Previous branch") : UiText.Get("Next branch"), icon, 24);
            int destination = index + (previous ? -1 : 1);
            button.IsEnabled = enabled && destination >= 0 && destination < count;
            button.Tag = id;
            button.Click += async (_, e) =>
            {
                e.Handled = true;
                if (button.IsEffectivelyEnabled) await select(destination);
            };
            return button;
        }

        var label = new TextBlock { Text = $"{index + 1} / {count}", FontSize = 11, LineHeight = 15,
            FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { Arrow(true), label, Arrow(false) } };
    }
}
