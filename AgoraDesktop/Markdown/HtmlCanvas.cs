using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class HtmlCanvas : Grid
{
    private readonly string _value;
    private readonly HtmlImageSet? _images;
    private readonly TextBlock _label = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly WebCircularProgress _spinner = new(32, 3, false) { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _loader;
    private Window? _window;
    private HtmlBrowser? _browser;
    private (Rect View, Rect Clip, double Scale)? _placed;
    private bool _failed, _retried;
    private bool _menuVisible;
    private readonly Image _still = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly DispatcherTimer _resume = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly Pointer _wheelPointer = new(Pointer.GetNextFreeId(), PointerType.Mouse, true);
    private ScrollViewer? _parent;
    private HtmlBrowser? _capturing;
    private bool _updateQueued;
    private (Color Background, Color Foreground, bool Dark) _palette;

    public HtmlCanvas(string value, HtmlImageSet? images = null)
    {
        _value = value;
        _images = images;
        Name = "HtmlPreviewCanvas";
        this.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        ActualThemeVariantChanged += ScheduleUpdate;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BackgroundProperty || e.Property == IsVisibleProperty) ScheduleUpdate(this, EventArgs.Empty);
        };
        _spinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        _label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        _loader = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12, Children = { _spinner, _label } };
        Children.Add(_still);
        _resume.Tick += (_, _) =>
        {
            _resume.Stop();
            if (Ready && !_menuVisible && !_transitioning) _browser?.Show(true);
        };
        Children.Add(_loader);
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window window) return;
            _window = window;
            _parent = this.FindAncestorOfType<ScrollViewer>();
            window.Opened += ScheduleUpdate;
            window.Activated += ScheduleUpdate;
            window.PropertyChanged += WindowChanged;
            window.Deactivated += Suspend;
            window.LayoutUpdated += Update;
            EffectiveViewportChanged += ViewportChanged;
            Update(null, EventArgs.Empty);
            ScheduleUpdate(this, EventArgs.Empty);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_window is not { } window) return;
            window.Opened -= ScheduleUpdate;
            window.Activated -= ScheduleUpdate;
            window.PropertyChanged -= WindowChanged;
            window.Deactivated -= Suspend;
            window.LayoutUpdated -= Update;
            EffectiveViewportChanged -= ViewportChanged;
            _window = null;
            _parent = null;
            Retire();
        };
    }

    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Window.IsActiveProperty)
            ScheduleUpdate(sender, EventArgs.Empty);
    }

    // Activation can arrive before Avalonia publishes IsActive and the final client size.
    // A static document may never see another layout pass after that notification.
    private void ScheduleUpdate(object? sender, EventArgs e)
    {
        if (_window == null || _updateQueued) return;
        _updateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _updateQueued = false;
            if (_window != null) Update(null, EventArgs.Empty);
        }, DispatcherPriority.Loaded);
    }

    private void Suspend(object? sender, EventArgs e) => Retire();

    private void Retire()
    {
        Stop();
        _failed = _retried = false;
    }
    private void ViewportChanged(object? sender, EffectiveViewportChangedEventArgs e) => Update(sender, e);
    internal bool Ready { get; private set; }
    internal bool Hosting => _browser != null;
    internal string? Failure { get; private set; }
    internal Task<string> EvaluateFixtureAsync(string script) => _browser!.EvaluateFixtureAsync(script);
    internal Task WheelFixtureAsync(double delta, int y = 36) => _browser!.WheelFixtureAsync(delta, y);
    internal bool Live => _browser?.Visible == true;
    internal nint BrowserHost => _browser?.Host ?? 0;
    private bool _transitioning;
    internal void Transition(bool active)
    {
        _transitioning = active;
        if (Ready) _browser?.Show(!active && !_menuVisible && !_resume.IsEnabled);
    }

    internal async Task FreezeAsync()
    {
        if (Ready && _browser != null) await RefreshStillAsync(_browser);
        Transition(true);
    }

    internal bool HasStill => _still.Source != null;
    public void Reload()
    {
        Retire();
        Failure = null;
        Update(null, EventArgs.Empty);
    }

    private void Stop()
    {
        _resume.Stop();
        SetStill(null);
        _browser?.Dispose();
        _browser = null;
        Ready = false;
        _placed = null;
    }

    private void SetStill(Bitmap? frame)
    {
        var previous = _still.Source as Bitmap;
        _still.Source = frame;
        previous?.Dispose();
    }

    // A child HWND and Avalonia present on different clocks. During parent motion
    // draw the last Chromium frame in the same visual tree as the text. The live
    // document stays mounted and resumes at the final position without reloading.
    private async Task RefreshStillAsync(HtmlBrowser browser)
    {
        if (_capturing == browser) return;
        _capturing = browser;
        try
        {
            using var data = await browser.CaptureAsync();
            if (_browser == browser) SetStill(new Bitmap(data));
        }
        catch (Exception) { /* Keep the last painted frame while the browser is busy. */ }
        finally { if (_capturing == browser) _capturing = null; }
    }

    private void OuterWheel(double ticks)
    {
        if (!Ready || _menuVisible || _parent == null || _window is not { IsActive: true } root ||
            this.TranslatePoint(default, root) is not { } position) return;
        RaiseEvent(new PointerWheelEventArgs(this, _wheelPointer, root, position, (ulong)Environment.TickCount64,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None,
            new Vector(0, ticks)));
    }

    internal void BrowserFailed()
    {
        if (_browser != null && !_retried)
        {
            _retried = true;
            Stop();
            ScheduleUpdate(this, EventArgs.Empty);
            return;
        }
        Fail();
    }

    private void Fail()
    {
        _failed = true;
        Stop();
        _loader.IsVisible = true;
        _loader.Opacity = 1;
        _spinner.IsVisible = false;
        _label.Text = UiText.Get("Preview unavailable");
    }

    private Color BrushColor(string role, Color fallback) =>
        this.TryFindResource(role, ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush.Color : fallback;

    private void Update(object? sender, EventArgs args)
    {
        if (_window is not { IsActive: true } window || window.WindowState == WindowState.Minimized ||
            !IsEffectivelyVisible || Bounds.Width < 1 || Bounds.Height < 1 ||
            window is MainWindow { HtmlOccluded: true } ||
            this.TranslatePoint(default, window) is not { } origin)
        {
            Retire();
            return;
        }
        var view = new Rect(origin, Bounds.Size);
        var clip = view.Intersect(new Rect(window.ClientSize));
        foreach (var scroll in this.GetVisualAncestors().OfType<ScrollViewer>())
        {
            if (scroll.TranslatePoint(default, window) is { } point)
                clip = clip.Intersect(new Rect(point, scroll.Viewport));
        }
        if (window is MainWindow main) clip = clip.Intersect(main.HtmlChatBounds());
        if (clip.Width < 1 || clip.Height < 1) { Retire(); return; }
        if (_failed) return;
        double scale = window.RenderScaling;
        bool menu = window is MainWindow { HtmlMenuVisible: true };
        var palette = (BrushColor("Surface", Colors.White), BrushColor("OnSurface", Color.FromRgb(22, 22, 22)),
            ActualThemeVariant == ThemeVariant.Dark);
        if (_palette != palette)
        {
            _palette = palette;
            if (_browser != null) Stop();
        }
        if (_placed == (view, clip, scale) && _menuVisible == menu) return;
        bool moving = Ready && _parent != null && _placed is { } old && old.View.Position != view.Position;
        _menuVisible = menu;
        _placed = (view, clip, scale);
        try
        {
            if (_browser == null)
            {
                if (window.TryGetPlatformHandle() is not { } handle)
                { Fail(); return; }
                _browser = DesktopPlatform.Current.CreatePreview(handle.Handle, _value, _palette.Background,
                    _palette.Foreground, _palette.Dark, BrowserFailed, OpenExternal, _images);
                _browser.Position(view, clip, scale);
                _ = StartAsync(_browser);
            }
            else
            {
                if (moving)
                {
                    if (!_resume.IsEnabled) _ = RefreshStillAsync(_browser);
                    _browser.Show(false);
                    _resume.Stop();
                    _resume.Start();
                }
                _browser.Position(view, clip, scale);
                if (Ready) _browser.Show(!_transitioning && !_menuVisible && !_resume.IsEnabled);
            }
        }
        catch (Exception e) { Failure = e.GetType().Name; Fail(); }
    }

    private async void OpenExternal(Uri uri)
    {
        if (_window is not { IsActive: true } window || !Ready || _menuVisible) return;
        try { await window.Launcher.LaunchUriAsync(uri); }
        catch (Exception) { /* The browser may be unavailable. Never navigate inside the preview. */ }
    }

    private async Task StartAsync(HtmlBrowser browser)
    {
        try
        {
            _spinner.IsVisible = _loader.IsVisible = true;
            _loader.Opacity = 1;
            _label.Text = UiText.Get("Loading preview");
            Failure = null;
            await browser.StartAsync(_parent == null ? null : OuterWheel).WaitAsync(TimeSpan.FromSeconds(20));
            if (_browser != browser) return;
            var firstFrame = RefreshStillAsync(browser);
            for (int i = 1; i <= 12; i++)
            {
                await Task.Delay(15);
                if (_browser != browser) return;
                _loader.Opacity = 1 - i / 12d;
            }
            _loader.IsVisible = false;
            browser.Show(!_transitioning && !_menuVisible);
            Ready = true;
            // Capture may run before the compositor has painted its first frame. Retry once
            // after showing this very browser. A retired page must never paint its successor.
            await firstFrame;
            if (ReferenceEquals(_browser, browser) && !HasStill) await RefreshStillAsync(browser);
        }
        catch (Exception e) { if (_browser == browser) { Failure = browser.Stage + ": " + e.GetType().Name; BrowserFailed(); } }
    }
}

public partial class MainWindow
{
    internal Rect HtmlChatBounds()
    {
        double top = TopBar.TranslatePoint(new Point(0, TopBar.Bounds.Height), this)?.Y ?? 60;
        double bottom = ComposerHost.TranslatePoint(default, this)?.Y ?? ClientSize.Height;
        foreach (var item in new Control[] { InteractionHost, ScrollBottomSlot, Snackbar })
            if (item.IsEffectivelyVisible && item.Opacity > 0 && item.TranslatePoint(default, this) is { } point)
                bottom = Math.Min(bottom, point.Y);
        return new Rect(0, top, ClientSize.Width, Math.Max(0, bottom - top));
    }
}
