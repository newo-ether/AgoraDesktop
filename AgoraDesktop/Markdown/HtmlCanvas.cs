using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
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
    private bool _failed;
    private bool _menuVisible;

    public HtmlCanvas(string value, HtmlImageSet? images = null)
    {
        _value = value;
        _images = images;
        Name = "HtmlPreviewCanvas";
        _spinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        _label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        _loader = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12, Children = { _spinner, _label } };
        Children.Add(_loader);
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window window) return;
            _window = window;
            window.Activated += Update;
            window.Deactivated += Suspend;
            window.LayoutUpdated += Update;
            EffectiveViewportChanged += ViewportChanged;
            Update(null, EventArgs.Empty);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_window is not { } window) return;
            window.Activated -= Update;
            window.Deactivated -= Suspend;
            window.LayoutUpdated -= Update;
            EffectiveViewportChanged -= ViewportChanged;
            _window = null;
            Stop();
        };
    }

    private void Suspend(object? sender, EventArgs e) => Stop();
    private void ViewportChanged(object? sender, EffectiveViewportChangedEventArgs e) => Update(sender, e);
    internal bool Ready { get; private set; }
    internal bool Hosting => _browser != null;
    internal string? Failure { get; private set; }
    internal Task<string> EvaluateFixtureAsync(string script) => _browser!.EvaluateFixtureAsync(script);
    public void Reload()
    {
        Stop();
        _failed = false;
        Failure = null;
        Update(null, EventArgs.Empty);
    }

    private void Stop()
    {
        _browser?.Dispose();
        _browser = null;
        Ready = false;
        _placed = null;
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

    private string BrushColor(string role, string fallback) =>
        this.TryFindResource(role, ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}" : fallback;

    private void Update(object? sender, EventArgs args)
    {
        if (_failed) return;
        if (_window is not { IsActive: true } window || window.WindowState == WindowState.Minimized ||
            !IsEffectivelyVisible || Bounds.Width < 1 || Bounds.Height < 1 ||
            window is MainWindow { HtmlOccluded: true } ||
            this.TranslatePoint(default, window) is not { } origin)
        {
            Stop();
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
        if (clip.Width < 1 || clip.Height < 1) { Stop(); return; }
        double scale = window.RenderScaling;
        bool menu = window is MainWindow { HtmlMenuVisible: true };
        if (_placed == (view, clip, scale) && _menuVisible == menu) return;
        _menuVisible = menu;
        _placed = (view, clip, scale);
        try
        {
            if (_browser == null)
            {
                if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { } handle)
                { Fail(); return; }
                _browser = new HtmlBrowser(handle.Handle, _value, BrushColor("Surface", "#ffffff"),
                    BrushColor("OnSurface", "#161616"), Fail, OpenExternal, _images);
                _browser.Position(view, clip, scale);
                _ = StartAsync(_browser);
            }
            else
            {
                _browser.Position(view, clip, scale);
                if (Ready) _browser.Show(!_menuVisible);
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
            await browser.StartAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (_browser != browser) return;
            for (int i = 1; i <= 12; i++)
            {
                await Task.Delay(15);
                if (_browser != browser) return;
                _loader.Opacity = 1 - i / 12d;
            }
            _loader.IsVisible = false;
            browser.Show(!_menuVisible);
            Ready = true;
        }
        catch (Exception e) { if (_browser == browser) { Failure = browser.Stage + ": " + e.GetType().Name; Fail(); } }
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
