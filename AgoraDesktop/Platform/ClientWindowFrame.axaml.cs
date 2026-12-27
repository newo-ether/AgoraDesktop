using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Stable public move/resize APIs delegate snapping and DPI transitions to the WM.
// A single client surface keeps toolbars, overlays and popups out of the drag zone.
public partial class ClientWindowFrame : UserControl
{
    private Window owner = null!;
    private Point? origin;
    private PointerPressedEventArgs? drag;

    public ClientWindowFrame() => InitializeComponent();

    internal static ClientWindowFrame Attach(Window window)
    {
        if (window.Content is not Control content) throw new InvalidOperationException("A window needs a client control.");
        var frame = new ClientWindowFrame { owner = window };
        window.WindowDecorations = WindowDecorations.None;
        window.TransparencyLevelHint = [WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None];
        window.Content = null;
        frame.Client.Content = content;
        window.Content = frame;
        frame.Connect();
        return frame;
    }

    internal void HostControls(Control controls)
    {
        SystemControls.Children.Add(controls);
    }

    internal void CaptionAction(string action)
    {
        if (action == "close") owner.Close();
        if (action == "minimize" && owner.CanMinimize) owner.WindowState = WindowState.Minimized;
        if (action == "toggle-maximized") ToggleSize();
    }

    private void Connect()
    {
        Minimize.Click += (_, _) => owner.WindowState = WindowState.Minimized;
        Maximize.Click += (_, _) => ToggleSize();
        Close.Click += (_, _) => owner.Close();
        DragRegion.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(DragRegion).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount % 2 == 0) { ToggleSize(); return; }
            drag = e;
            origin = e.GetPosition(this);
            e.Pointer.Capture(DragRegion);
        };
        DragRegion.PointerReleased += (_, e) => { ResetDrag(); e.Pointer.Capture(null); };
        DragRegion.PointerCaptureLost += (_, _) => ResetDrag();
        DragRegion.PointerMoved += (_, e) =>
        {
            if (origin is not { } start || drag == null ||
                !e.GetCurrentPoint(DragRegion).Properties.IsLeftButtonPressed) return;
            var delta = e.GetPosition(this) - start;
            if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 3) return;
            var press = drag;
            ResetDrag();
            owner.BeginMoveDrag(press);
        };

        Grip(WindowEdge.West, StandardCursorType.LeftSide, HorizontalAlignment.Left, VerticalAlignment.Stretch);
        Grip(WindowEdge.East, StandardCursorType.RightSide, HorizontalAlignment.Right, VerticalAlignment.Stretch);
        Grip(WindowEdge.North, StandardCursorType.TopSide, HorizontalAlignment.Stretch, VerticalAlignment.Top);
        Grip(WindowEdge.South, StandardCursorType.BottomSide, HorizontalAlignment.Stretch, VerticalAlignment.Bottom);
        Grip(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top);
        Grip(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top);
        Grip(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom);
        Grip(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom);
        owner.PropertyChanged += (_, change) =>
        {
            if (change.Property == Window.WindowStateProperty || change.Property == Window.CanResizeProperty ||
                change.Property == Window.CanMinimizeProperty || change.Property == Window.CanMaximizeProperty ||
                change.Property == Window.IsActiveProperty || change.Property == TopLevel.ActualTransparencyLevelProperty)
                UpdateAppearance();
        };
        owner.Opened += (_, _) => UpdateAppearance();
        UpdateAppearance();
    }

    private void ResetDrag() { origin = null; drag = null; }
    private void ToggleSize()
    {
        if (owner.WindowState == WindowState.Maximized) owner.WindowState = WindowState.Normal;
        else if (owner.CanMaximize && owner.CanResize) owner.WindowState = WindowState.Maximized;
    }

    private void Grip(WindowEdge edge, StandardCursorType cursor, HorizontalAlignment h, VerticalAlignment v)
    {
        bool x = h == HorizontalAlignment.Stretch, y = v == VerticalAlignment.Stretch;
        var grip = new Border
        {
            HorizontalAlignment = h, VerticalAlignment = v, Background = Brushes.Transparent,
            Width = x ? double.NaN : y ? 4 : 9, Height = y ? double.NaN : x ? 4 : 9, Cursor = new Cursor(cursor)
        };
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || !Handles.IsVisible) return;
            owner.BeginResizeDrag(edge, e);
            e.Handled = true;
        };
        Handles.Children.Add(grip);
    }

    private void UpdateAppearance()
    {
        var state = owner.WindowState;
        bool floating = state == WindowState.Normal;
        bool transparent = owner.ActualTransparencyLevel == WindowTransparencyLevel.Transparent;
        if (transparent) owner.Background = Brushes.Transparent;
        else owner.ClearValue(TemplatedControl.BackgroundProperty);
        Surface.CornerRadius = new CornerRadius(transparent && floating ? 10 : 0);
        Caption.IsVisible = state != WindowState.FullScreen;
        Caption.Opacity = owner.IsActive ? 1 : .66;
        Handles.IsVisible = floating && owner.CanResize;
        Minimize.IsVisible = owner.CanMinimize;
        Maximize.IsVisible = owner.CanMaximize && owner.CanResize;
        bool restore = state == WindowState.Maximized;
        SizeGlyph.Data = Geometry.Parse(restore
            ? "M1.5,3.5 H8.5 V10.5 H1.5 Z M3.5,3.5 V1.5 H10.5 V8.5 H8.5"
            : "M1.5,1.5 H10.5 V10.5 H1.5 Z");
        AutomationProperties.SetName(Close, UiText.Get("Close"));
        AutomationProperties.SetName(Minimize, UiText.Get("Minimize"));
        AutomationProperties.SetName(Maximize, UiText.Get(restore ? "Restore" : "Maximize"));
    }
}
