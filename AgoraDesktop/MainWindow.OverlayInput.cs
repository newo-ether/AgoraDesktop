using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    // A modal owns input only. Keep the underlying controls in their actual command
    // states, including changes arriving from a stream while the modal is open.
    private Control? ActiveOverlay
    {
        get
        {
            if (_attachmentViewer is not null) return _attachmentViewer;
            if (_moreMenu is not null) return _moreMenu;
            if (_pageDialog is not null) return _pageDialog;
            if (_settingsShell is not null) return _settingsShell;
            if (DetailLayer.IsVisible) return DetailLayer;
            return Scrim.IsVisible ? Drawer : null;
        }
    }

    private bool OutsideInputLayer(object? target)
    {
        if (target is not Visual visual) return false;
        if (ActiveOverlay is { } layer) return !ReferenceEquals(layer, visual) && !layer.IsVisualAncestorOf(visual);
        return !_drawerOpen && Drawer.IsVisualAncestorOf(visual);
    }

    private void InitializeOverlayInput()
    {
        KeyboardNavigation.SetTabNavigation(DetailLayer, KeyboardNavigationMode.Cycle);
        AddHandler(GettingFocusEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.NewFocusedElement)) e.TryCancel();
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        // The old focus can survive until a newly mounted dialog gets its first layout.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.Source)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.Source)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void UpdateOverlayInput()
    {
        var layer = ActiveOverlay;
        Chat.IsHitTestVisible = layer is null;
        Drawer.IsHitTestVisible = _drawerOpen && (layer is null || layer == Drawer);
        KeyboardNavigation.SetTabNavigation(Drawer, !_drawerOpen ? KeyboardNavigationMode.None :
            layer == Drawer ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
        DetailLayer.IsHitTestVisible = layer == DetailLayer;
        if (_settingsShell is { } settings)
        {
            KeyboardNavigation.SetTabNavigation(settings, KeyboardNavigationMode.Cycle);
            settings.IsHitTestVisible = layer == settings;
        }
        if (_pageDialog is { } dialog) dialog.IsHitTestVisible = layer == dialog;
    }
}
