using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

// The structural shell remains in MainWindow.axaml so its automation names,
// tab cycle and scroll overlay stay in the original window name scope.
internal sealed class ChatDetailSheet : Grid
{
    private double _detailFraction;
    private double _detailVelocity;
    private double _detailTarget;
    private bool _detailClosing;
    private long _detailLastTick;
    private FrameTimer? _detailTimer;
    private IInputElement? _detailFocusReturn;
    private Point? _detailDrag;
    private double _detailDragFraction;
    private bool _suppressDetailClick;
    private bool _detailsExpanded, _composerSettingsSheet;
    private MaterialPageFade? _detailPageFade;
    private IDisposable? handleInk;
    private Window window = null!;
    private Control focusFallback = null!;
    private Func<bool> reducedMotion = null!;
    private Visit? current;
    private IPointer? captured;
    private Action? onDismissed;
    private bool disposed;
    private bool ReducedMotion => reducedMotion();

    public event Action? Opening;
    public event Action? Dismissed;
    public object? ActiveContent => IsOpen ? current?.Model : null;
    public bool IsOpen => !disposed && current != null && !_detailClosing;

    // Identity is per opening, even when the same chat reopens the same title.
    internal sealed class Visit(ChatDetailSheet sheet, object? model)
    {
        internal object? Model { get; } = model;
        public bool IsCurrent => sheet.IsOpen && ReferenceEquals(sheet.current, this);

        public void Expand()
        {
            if (!IsCurrent) return;
            sheet._detailsExpanded = true;
            sheet.AnimateDetails(.94);
        }

        public void Dismiss(Action afterClose)
        {
            if (!IsCurrent) return;
            sheet.onDismissed = afterClose;
            sheet.HideDetails();
        }
    }

    private StackPanel DetailContent = null!;
    private Grid DetailLayout = null!;
    private Border DetailSurface = null!;
    private Button DetailHandle = null!;
    private Border DetailHandleMark = null!;
    private Grid DetailHeader = null!;
    private Border DetailRule = null!;
    private Border DetailBackdrop = null!;
    private Button DetailBack = null!;
    private TextBlock DetailTitle = null!;
    private TextBlock DetailStats = null!;
    private ScrollViewer DetailScroll = null!;
    private Button CloseDetails = null!;

    public void Initialize(Window window, Control focusFallback, Func<bool> reducedMotion)
    {
        this.window = window;
        this.focusFallback = focusFallback;
        this.reducedMotion = reducedMotion;
        DetailContent = window.FindControl<StackPanel>(nameof(DetailContent))!;
        DetailLayout = window.FindControl<Grid>(nameof(DetailLayout))!;
        DetailSurface = window.FindControl<Border>(nameof(DetailSurface))!;
        DetailHandle = window.FindControl<Button>(nameof(DetailHandle))!;
        DetailHandleMark = window.FindControl<Border>(nameof(DetailHandleMark))!;
        DetailHeader = window.FindControl<Grid>(nameof(DetailHeader))!;
        DetailRule = window.FindControl<Border>(nameof(DetailRule))!;
        DetailBackdrop = window.FindControl<Border>(nameof(DetailBackdrop))!;
        DetailBack = window.FindControl<Button>(nameof(DetailBack))!;
        DetailTitle = window.FindControl<TextBlock>(nameof(DetailTitle))!;
        DetailStats = window.FindControl<TextBlock>(nameof(DetailStats))!;
        DetailScroll = window.FindControl<ScrollViewer>(nameof(DetailScroll))!;
        CloseDetails = window.FindControl<Button>(nameof(CloseDetails))!;
        DetailHandle.Click += ToggleDetails;
        DetailBackdrop.PointerPressed += DismissDetails;
        CloseDetails.Click += CloseDetailsClick;
        SmoothScroll.Attach(DetailScroll, reducedMotion);
        WebOverlayScrollBar.Attach(DetailScroll, reducedMotion);
        _detailTimer = new FrameTimer(this, TickDetails);
        DetailContent.SizeChanged += (_, _) =>
        {
            if (_composerSettingsSheet && IsVisible && !_detailClosing) DrawDetails();
        };
        DetailHandle.PointerPressed += (_, e) =>
        {
            if (!IsOpen || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _detailTimer.Stop(); _detailVelocity = 0;
            _detailDrag = e.GetPosition(this); _detailDragFraction = _detailFraction;
            captured = e.Pointer;
            captured.Capture(DetailHandle);
        };
        DetailHandle.PointerMoved += (_, e) =>
        {
            if (_detailDrag is not { } start) return;
            _detailFraction = Math.Clamp(_detailDragFraction + (start.Y - e.GetPosition(this).Y) / Math.Max(1, window.ClientSize.Height), 0, .94);
            DrawDetails();
        };
        DetailHandle.PointerReleased += (_, e) =>
        {
            if (_detailDrag is not { } start) return;
            double delta = e.GetPosition(this).Y - start.Y;
            _detailDrag = null; captured = null; e.Pointer.Capture(null);
            if (Math.Abs(delta) > 24)
            {
                _suppressDetailClick = true;
                if (delta > 0 && _detailFraction <= .45) { HideDetails(); return; }
                _detailsExpanded = delta < 0 && _detailFraction > .45;
            }
            AnimateDetails(_detailsExpanded ? .94 : .45);
        };
        DetailHandle.PointerCaptureLost += (_, _) =>
        {
            if (_detailDrag is null) return;
            _detailDrag = null; captured = null; AnimateDetails(_detailsExpanded ? .94 : .45);
        };
        DetailScroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (_detailClosing || e.KeyModifiers != KeyModifiers.None || !SmoothScroll.OwnsVerticalWheel(DetailScroll, e)) return;
            if (e.Delta.Y > 0 && DetailScroll.Offset.Y <= 0 && _detailsExpanded)
            {
                SmoothScroll.Stop(DetailScroll);
                _detailsExpanded = false; AnimateDetails(.45); e.Handled = true;
            }
            else if (e.Delta.Y < 0 && !_detailsExpanded)
            {
                SmoothScroll.Stop(DetailScroll);
                _detailsExpanded = true; AnimateDetails(.94); e.Handled = true;
            }
        }, RoutingStrategies.Bubble, true);
        window.Closed += (_, _) =>
        {
            disposed = true;
            current = null;
            onDismissed = null;
            CancelDrag();
            _detailTimer.Stop();
            _detailPageFade?.Finish();
            handleInk?.Dispose();
            handleInk = null;
        };
    }

    private void CancelDrag()
    {
        _detailDrag = null;
        _suppressDetailClick = false;
        var pointer = captured;
        captured = null;
        if (pointer?.Captured == DetailHandle) pointer.Capture(null);
    }

    public Visit Open(string title, object? model = null, bool settings = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        _detailTimer!.Stop();
        CancelDrag();
        _detailPageFade?.Finish();
        onDismissed = null;
        var next = current = new Visit(this, model);
        SmoothScroll.Stop(DetailScroll);
        _composerSettingsSheet = settings;
        DetailLayout.RowDefinitions = new RowDefinitions(settings ? "48,0,*" : "28,57,*");
        DetailHeader.IsVisible = DetailRule.IsVisible = !settings;
        DetailHandleMark.Width = settings ? 32 : 36;
        DetailHandleMark.Height = settings ? 4 : 5;
        handleInk?.Dispose();
        handleInk = DetailHandleMark.Bind(Border.BackgroundProperty, this.GetResourceObservable(settings ? "Muted" : "HandleInk"));
        DetailContent.Margin = default;
        if (!IsVisible) _detailFocusReturn = window.FocusManager?.GetFocusedElement();
        DetailBack.IsVisible = false;
        DetailContent.Opacity = 1; DetailContent.RenderTransform = null;
        DetailScroll.Margin = new Thickness(24, 4, 24, 32);
        _detailsExpanded = false; _detailClosing = false;
        _detailFraction = 0; _detailVelocity = 0;
        DetailStats.IsVisible = false; DetailTitle.FontSize = 22; DetailTitle.LineHeight = 28;
        DetailTitle.Text = title; DetailContent.Children.Clear(); DetailContent.Spacing = 0;
        IsVisible = true; DetailSurface.IsHitTestVisible = true; DetailScroll.Offset = default;
        Opening?.Invoke();
        DrawDetails(); AnimateDetails(.45);
        if (settings) DetailHandle.Focus(); else CloseDetails.Focus();
        return next;
    }
    public void ResizeDetails()
    {
        if (DetailSurface is not null && IsVisible) DrawDetails();
    }
    private void ToggleDetails(object? sender, RoutedEventArgs e)
    {
        if (_suppressDetailClick) { _suppressDetailClick = false; return; }
        if (!IsOpen) return;
        _detailsExpanded = !_detailsExpanded;
        AnimateDetails(_detailsExpanded ? .94 : .45);
    }
    private void DismissDetails(object? sender, PointerPressedEventArgs e) { HideDetails(); e.Handled = true; }
    private void CloseDetailsClick(object? sender, RoutedEventArgs e) => HideDetails();
    public void HideDetails()
    {
        if (!IsOpen) return;
        CancelDrag();
        _detailPageFade?.Finish();
        SmoothScroll.Stop(DetailScroll);
        _detailClosing = true; DetailSurface.IsHitTestVisible = false;
        DetailHandle.Focus();
        AnimateDetails(0);
    }
    private void AnimateDetails(double target)
    {
        _detailTarget = target;
        if (ReducedMotion)
        {
            _detailFraction = target; _detailVelocity = 0; DrawDetails();
            if (_detailClosing) FinishDetailsClose();
            return;
        }
        _detailLastTick = Stopwatch.GetTimestamp();
        _detailTimer!.Start();
    }

    private void TickDetails()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Math.Clamp((double)(now - _detailLastTick) / Stopwatch.Frequency, 0, .05);
        _detailLastTick = now;
        if (MaterialSheetMotion.Advance(ref _detailFraction, ref _detailVelocity, _detailTarget, elapsed))
            _detailTimer!.Stop();
        DrawDetails();
        if (_detailClosing && !_detailTimer!.IsEnabled) FinishDetailsClose();
    }

    private void DrawDetails()
    {
        double height = window.ClientSize.Height * _detailFraction;
        if (_composerSettingsSheet)
        {
            // The composer settings sheet wraps content up to half the window, then expands to fit.
            double full = Math.Min(Bounds.Height > 0 ? Bounds.Height : window.ClientSize.Height, 48 + DetailContent.DesiredSize.Height);
            double partial = Math.Min(full, window.ClientSize.Height / 2);
            height = _detailFraction <= .45 ? partial * _detailFraction / .45
                : partial + (full - partial) * (_detailFraction - .45) / (.94 - .45);
        }
        DetailSurface.Height = Math.Max(0, height);
        double shade = _composerSettingsSheet ? Math.Min(1, height / (48 + DetailContent.DesiredSize.Height)) : _detailFraction;
        DetailBackdrop.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(Math.Round(shade * .32 * 255), 0, 255), 0, 0, 0));
    }

    private void FinishDetailsClose()
    {
        var completed = onDismissed;
        onDismissed = null;
        current = null;
        _detailTimer!.Stop();
        handleInk?.Dispose();
        handleInk = null;
        IsVisible = false;
        _detailClosing = false;
        DetailSurface.IsHitTestVisible = true;
        DetailContent.Children.Clear();
        Dismissed?.Invoke();
        if (current != null || disposed) return;
        var focus = _detailFocusReturn;
        _detailFocusReturn = null;
        if (focus is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control) control.Focus();
        else focusFallback.Focus();
        if (current == null && !disposed) completed?.Invoke();
    }

    public void ChangePage(bool animate)
    {
        _detailPageFade?.Finish();
        if (!animate || ReducedMotion || DetailContent.Children.Count == 0)
        {
            DetailContent.Children.Clear();
            return;
        }

        // Keep the outgoing viewport at its own scroll position while the next page starts at the top.
        var previous = new StackPanel { Spacing = DetailContent.Spacing, Width = DetailContent.Bounds.Width };
        var rows = DetailContent.Children.ToArray();
        DetailContent.Children.Clear();
        previous.Children.AddRange(rows);
        var layer = new Canvas { ClipToBounds = true, Margin = DetailScroll.Margin, Children = { previous } };
        Canvas.SetTop(previous, -DetailScroll.Offset.Y);
        var host = (Grid)DetailScroll.Parent!;
        Grid.SetRow(layer, Grid.GetRow(DetailScroll));
        host.Children.Insert(host.Children.IndexOf(DetailScroll), layer);
        _detailPageFade ??= new MaterialPageFade(this);
        _detailPageFade.Start(layer, DetailContent, () => host.Children.Remove(layer));
    }
}
