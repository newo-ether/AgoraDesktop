using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Centered WebUI dialog: retained modal ownership includes its 150ms exit.
public class MaterialPageDialog : Grid
{
    public TextBlock Heading { get; }
    public Border Surface { get; }
    public StackPanel Section { get; } = new() { Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Stretch };
    public StackPanel Footer { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8,
        Margin = new Thickness(0, 24, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
    protected readonly Border _scrim = new() { Background = new SolidColorBrush(Color.FromArgb(82, 0, 0, 0)) };
    private readonly MaterialDialogMotion _motion;
    protected readonly bool _reduced;
    private readonly TaskCompletionSource<string?> _completion = new();
    private string? _dismissResult;
    protected bool IsClosing { get; private set; }
    public Task<string?> Completion => _completion.Task;
    public bool CanDismiss { get; set; } = true;
    private double _preferredWidth = 480;
    public double PreferredWidth
    {
        get => _preferredWidth;
        set { _preferredWidth = value; Resize(); }
    }

    public MaterialPageDialog(string title, bool reduced)
    {
        Name = "PageDialogLayer";
        Focusable = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        _reduced = reduced;
        AddHandler(PointerWheelChangedEvent, (_, e) => SmoothScroll.DialogWheel(this, e, () => _reduced),
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Heading = new TextBlock { Name = "PageDialogTitle", Text = title, FontSize = 23, LineHeight = 29,
            FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 16) };
        Section.Children.Add(Heading);
        Surface = new Border { Name = "PageDialogSurface", CornerRadius = new CornerRadius(28), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = Section } };
        _motion = new MaterialDialogMotion(this, Surface, _scrim, reduced);
        Surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        Children.Add(_scrim); Children.Add(Surface);
        _scrim.PointerPressed += (_, e) => { Dismiss(); e.Handled = true; };
        // Consume only Escape. Marking any other KeyDown as handled makes Avalonia drop the
        // WM_CHAR that follows it, which would silently block typing in the dialog's fields.
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; } };
        SizeChanged += (_, _) => Resize();
        AttachedToVisualTree += (_, _) => { Resize(); Animate(false); };
        DetachedFromVisualTree += (_, _) => _motion.Stop();
    }

    protected virtual void Resize()
    {
        Surface.Width = Math.Min(PreferredWidth, Math.Max(0, Bounds.Width - 32));
        Surface.MaxHeight = Math.Max(0, Bounds.Height - 48);
    }

    // Mount after the dialog content. The caller owns primary validation and acceptance.
    internal Button AddActions(string cancelName, Button? primary = null, string cancelText = "Cancel")
    {
        var cancel = MaterialControls.DialogAction(cancelText, cancelName);
        cancel.Click += (_, _) => Dismiss();
        Footer.Children.Add(cancel);
        if (primary != null) Footer.Children.Add(primary);
        Section.Children.Add(Footer);
        return cancel;
    }

    public void Dismiss(string? result = null)
    {
        if (IsClosing || !CanDismiss) return;
        IsClosing = true;
        _dismissResult = result;
        Section.IsHitTestVisible = false;
        Focus();
        Animate(true, () => _completion.TrySetResult(result));
    }

    // Exit cannot depend on another animation frame. Preserve a decision
    // already made by the user, even during the 150 ms closing transition.
    internal void FinishForExit()
    {
        IsClosing = true;
        _motion.Stop();
        _completion.TrySetResult(_dismissResult);
    }

    protected virtual void Animate(bool closing, Action? finish = null) => _motion.Animate(closing, finish);
}
