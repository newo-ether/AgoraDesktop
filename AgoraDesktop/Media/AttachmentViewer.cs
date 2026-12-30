using System.Collections.Generic;
using System.Linq;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class AttachmentViewer : Grid
{
    private readonly MessageAttachment[] _items;
    private readonly string _root;
    private readonly bool _reduced;
    private readonly Grid _viewport = new() { Name = "AttachmentImageViewport", ClipToBounds = true, Background = Brushes.Black };
    private readonly TextBlock _count = new() { FontSize = 14, LineHeight = 20 };
    private readonly Button _previous, _next;
    private readonly TaskCompletionSource _completion = new();
    private readonly MatrixTransform _pictureTransform = new();
    private (double X, double Y) _pan;
    private double _wheelTarget;
    private Point _wheelAnchor;
    private bool _wheeling;
    internal double Zoom => _zoom;
    private AttachmentPreviewImage? _image;
    private AttachmentVideoPlayer? _video;
    private Task _releasedVideos = Task.CompletedTask;
    public Task Release => Task.WhenAll(_releasedVideos, _video?.Release ?? Task.CompletedTask);
    private Point? _drag;
    private Point _dragPan;
    private double _zoom = 1;
    private double? _pinchZoom;
    private FrameTimer? _zoomMotion;
    private readonly ScaleTransform _windowScale = new(.96, .96);
    private readonly Grid _surface = new() { Name = "AttachmentViewerSurface", Opacity = 0, RenderTransformOrigin = RelativePoint.Center };
    private readonly Border _backdrop = new() { Name = "AttachmentViewerBackdrop", Background = Brushes.Black, Opacity = 0 };
    private readonly FrameTimer _appearance;
    private bool _closing;
    private Action? _paintAppearance;
    public bool IsTransitioning => _appearance.IsEnabled;
    public Button CloseButton { get; }
    public int Index { get; private set; }
    public Task Completion => _completion.Task;

    public AttachmentViewer(MessageAttachment[] items, int index, string root, bool reduced, bool pictureGallery = false)
    {
        _items = items; _root = root; _reduced = reduced;
        if (pictureGallery && items.Length > 1 && Array.TrueForAll(items, item => item.Type == "image"))
            EnablePicturePaging();
        Name = "AttachmentViewer"; Background = Brushes.Transparent; Focusable = true;
        _appearance = new FrameTimer(this, () => _paintAppearance?.Invoke());
        _surface.RenderTransform = _windowScale;
        if (_reduced) _windowScale.ScaleX = _windowScale.ScaleY = 1;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        Children.Add(_backdrop); Children.Add(_surface); _surface.Children.Add(_viewport);
        if (items.Length == 1 && items[0].Type == "file")
        {
            _backdrop.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
            _viewport.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        }
        var controls = new Grid { Name = "AttachmentViewerControls", ColumnDefinitions = new ColumnDefinitions("*,12,48"),
            Margin = new Thickness(20, 24, 24, 0), VerticalAlignment = VerticalAlignment.Top };
        var badge = new Border { Name = "AttachmentViewerCount", CornerRadius = new CornerRadius(999), Padding = new Thickness(18, 10),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = _count };
        badge.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        _count.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        controls.Children.Add(badge);
        CloseButton = IconButton("CloseAttachmentViewer", UiText.Get("Close"), "M18.3 5.71 12 12l6.3 6.29-1.42 1.42L10.59 13.41 4.3 19.71l-1.42-1.42L9.17 12 2.88 5.71 4.3 4.29l6.29 6.3 6.29-6.3z");
        Grid.SetColumn(CloseButton, 2); controls.Children.Add(CloseButton); _surface.Children.Add(controls);
        CloseButton.Click += (_, _) => Close();
        const string chevron = "M8.59 16.59L10 18l6-6-6-6-1.41 1.41L13.17 12z";
        _previous = IconButton("PreviousAttachment", UiText.Get("Previous"), chevron);
        ((Control)_previous.Content!).RenderTransform = new RotateTransform(180);
        _previous.HorizontalAlignment = HorizontalAlignment.Left; _previous.Margin = new Thickness(20, 0, 0, 0);
        _next = IconButton("NextAttachment", UiText.Get("Next"), chevron);
        _next.HorizontalAlignment = HorizontalAlignment.Right; _next.Margin = new Thickness(0, 0, 20, 0);
        _previous.VerticalAlignment = _next.VerticalAlignment = VerticalAlignment.Center;
        _previous.IsVisible = _next.IsVisible = items.Length > 1;
        _previous.Click += (_, _) => Navigate(Index - 1); _next.Click += (_, _) => Navigate(Index + 1);
        _surface.Children.Add(_previous); _surface.Children.Add(_next);
        KeyDown += (_, e) =>
        {
            if (_closing) { e.Handled = true; return; }
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == Key.Left && _items.Length > 1) { Navigate(Index - 1); e.Handled = true; }
            else if (e.Key == Key.Right && _items.Length > 1) { Navigate(Index + 1); e.Handled = true; }
        };
        _viewport.GestureRecognizers.Add(new PinchGestureRecognizer());
        _viewport.Pinch += (_, e) =>
        {
            if (_closing || _image?.IsImageLoaded != true || !double.IsFinite(e.Scale) || e.Scale <= 0) return;
            _zoomMotion?.Stop(); _drag = null; _pinchZoom ??= _zoom;
            ApplyZoom(_pinchZoom.Value * e.Scale, e.ScaleOrigin); e.Handled = true;
        };
        _viewport.PinchEnded += (_, _) => _pinchZoom = null;
        _viewport.PointerWheelChanged += (_, e) => { if (WheelZoom(e.Delta.Y, e.GetPosition(_viewport))) e.Handled = true; };
        _viewport.PointerPressed += (_, e) =>
        {
            if (_closing || _pinchZoom is not null || e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(_viewport).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(_viewport);
            if (e.ClickCount == 2) { ToggleZoom(point); e.Handled = true; return; }
            if (_zoom <= 1) return;
            _zoomMotion?.Stop(); _drag = point; _dragPan = new Point(_pan.X, _pan.Y); e.Pointer.Capture(_viewport); e.Handled = true;
        };
        _viewport.PointerMoved += (_, e) =>
        {
            if (_closing || _pinchZoom is not null || _drag is not { } start) return;
            var delta = e.GetPosition(_viewport) - start; _pan.X = _dragPan.X + delta.X; _pan.Y = _dragPan.Y + delta.Y; ClampPan();
        };
        _viewport.PointerReleased += (_, e) => { _drag = null; e.Pointer.Capture(null); };
        _viewport.PointerCaptureLost += (_, _) => _drag = null;
        _viewport.SizeChanged += (_, _) => { _zoomMotion?.Stop(); _pinchZoom = null; _pan = default; ClampPan(); };
        AttachedToVisualTree += (_, _) => { if (!_closing) AnimateAppearance(false); };
        DetachedFromVisualTree += (_, _) => { _zoomMotion?.Stop(); _appearance.Stop(); _paintAppearance = null; _completion.TrySetResult(); };
        Navigate(index);
    }

    private Button IconButton(string name, string label, string geometry)
    {
        var icon = new MaterialIcon { Data = StreamGeometry.Parse(geometry), Width = 24, Height = 24 };
        var button = MaterialControls.IconButton(name, label, icon, 48);
        button.Classes.Add("attachmentViewerAction");
        button.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        button.Bind(Button.ForegroundProperty, this.GetResourceObservable("Muted"));
        return button;
    }

    private void Navigate(int index)
    {
        if (index < 0 || index >= _items.Length) return;
        Index = index; _zoomMotion?.Stop(); _pinchZoom = null; _drag = null; _zoom = 1; _pan = default; ClampPan();
        var previousVideo = _video; _video = null;
        if (_pages == null) _viewport.Children.Clear();
        if (previousVideo is not null) _releasedVideos = Task.WhenAll(_releasedVideos, previousVideo.Release);
        var item = _items[index];
        if (item.Type == "file")
        {
            _image = null;
            Control body;
            if (item.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || item.Name.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
            {
                var markdown = new MarkdownView(); markdown.Update(item.Text ?? ""); body = markdown;
            }
            else
            {
                var text = new SelectableTextBlock { Name = "AttachmentFileText", Text = item.Text ?? "", FontSize = 13, LineHeight = 20,
                    TextWrapping = TextWrapping.NoWrap };
                text.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface")); body = text;
            }
            _viewport.Children.Add(new ScrollViewer { Name = "AttachmentFileContent", Padding = new Thickness(24, 92, 24, 32), Content = body,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
            _count.Text = item.Name;
        }
        else if (item.Type == "video")
        {
            _image = null;
            var video = new AttachmentVideoPlayer(item.Path, _root, _reduced); _video = video;
            video.PlaybackLoaded += success => { if (success) video.Play(); };
            _viewport.Children.Add(video); _count.Text = $"{index + 1} / {_items.Length}";
        }
        else if (_pages != null)
        {
            MountPictures();
            _count.Text = $"{index + 1} / {_items.Length}";
        }
        else
        {
            _image = new AttachmentPreviewImage(item.Path, _root, true, _reduced) { RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = _pictureTransform };
            _viewport.Children.Add(_image); _count.Text = $"{index + 1} / {_items.Length}";
        }
        _count.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetName(this, item.Name);
        _previous.IsEnabled = index > 0; _next.IsEnabled = index < _items.Length - 1;
    }

    internal bool WheelZoom(double delta, Point point)
    {
        if (_closing || _image?.IsImageLoaded != true || _pinchZoom != null || _drag != null ||
            !double.IsFinite(delta) || delta == 0 || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) return false;
        bool running = _wheeling && _zoomMotion?.IsEnabled == true;
        _wheelAnchor = point;
        _wheelTarget = Math.Clamp((running ? _wheelTarget : _zoom) * Math.Pow(1.2, delta), 1, 10);
        if (running) return true;
        _zoomMotion?.Stop();
        if (_reduced) { ApplyZoom(_wheelTarget, point); return true; }
        _wheeling = true;
        long last = Stopwatch.GetTimestamp();
        _zoomMotion = new FrameTimer(this, () =>
        {
            long now = Stopwatch.GetTimestamp();
            double remaining = (_zoom - _wheelTarget) * Math.Exp(-Stopwatch.GetElapsedTime(last, now).TotalSeconds / .045);
            last = now;
            if (Math.Abs(remaining) < .0005) { ApplyZoom(_wheelTarget, _wheelAnchor); _zoomMotion?.Stop(); }
            else ApplyZoom(_wheelTarget + remaining, _wheelAnchor);
        });
        _zoomMotion.Start();
        return true;
    }

    private void ApplyZoom(double zoom, Point point)
    {
        if (_closing || _image?.IsImageLoaded != true || !double.IsFinite(zoom) || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        zoom = Math.Clamp(zoom, 1, 10);
        if (_paging != null || _settle != null || _offset != 0) ResetPaging();
        double ratio = zoom / _zoom;
        _pan.X = (point.X - _viewport.Bounds.Width / 2) * (1 - ratio) + _pan.X * ratio;
        _pan.Y = (point.Y - _viewport.Bounds.Height / 2) * (1 - ratio) + _pan.Y * ratio;
        _zoom = zoom; ClampPan();
    }

    private void ClampPan()
    {
        double x = _viewport.Bounds.Width * (_zoom - 1) / 2, y = _viewport.Bounds.Height * (_zoom - 1) / 2;
        _pan.X = Math.Clamp(_pan.X, -x, x); _pan.Y = Math.Clamp(_pan.Y, -y, y);
        _pictureTransform.Matrix = new Matrix(_zoom, 0, 0, _zoom, _pan.X, _pan.Y);
    }

    internal void ToggleZoom(Point point)
    {
        _wheeling = false;
        _zoomMotion?.Stop();
        double from = _zoom, target = from <= 1.05 ? 3 : 1;
        if (_reduced) { ApplyZoom(target, point); return; }
        long started = Stopwatch.GetTimestamp();
        _zoomMotion = new FrameTimer(this, () =>
        {
            double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            double progress = 1 - (1 + 20 * seconds) * Math.Exp(-20 * seconds);
            if (1 - progress < .001) { ApplyZoom(target, point); _zoomMotion?.Stop(); return; }
            ApplyZoom(from + (target - from) * progress, point);
        });
        _zoomMotion.Start();
    }

    private void AnimateAppearance(bool closing)
    {
        _appearance.Stop();
        double alpha = _surface.Opacity, backdrop = _backdrop.Opacity, scale = _windowScale.ScaleX;
        double alphaDuration = closing ? 180 : 220, scaleDuration = closing ? 220 : 300;
        double targetAlpha = closing ? 0 : 1, targetScale = _reduced || !closing ? 1 : .96;
        var fade = MotionClock.Standard;
        var spatial = closing ? MotionClock.Bezier(.4, 0, 1, 1) : fade;
        long started = Stopwatch.GetTimestamp();
        _paintAppearance = () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            double a = fade.Ease(Math.Clamp(elapsed / alphaDuration, 0, 1));
            double s = spatial.Ease(Math.Clamp(elapsed / scaleDuration, 0, 1));
            _surface.Opacity = alpha + (targetAlpha - alpha) * a;
            _backdrop.Opacity = backdrop + (targetAlpha - backdrop) * a;
            _windowScale.ScaleX = _windowScale.ScaleY = scale + (targetScale - scale) * s;
            if (elapsed < (_reduced ? alphaDuration : scaleDuration)) return;
            _appearance.Stop(); _paintAppearance = null;
            if (closing) _completion.TrySetResult();
        };
        _appearance.Start();
    }

    public void Close()
    {
        if (_closing || _completion.Task.IsCompleted) return;
        _closing = true; _surface.IsHitTestVisible = false; _zoomMotion?.Stop(); _drag = null; _pinchZoom = null;
        ResetPaging();
        AnimateAppearance(true);
    }

    // Keep just the current picture and the adjacent pages mounted. Never
    // detach and re-decode the picture currently visible at the end of a drag.
    private Dictionary<int, Border>? _pages;
    private FrameTimer? _settle;
    private IPointer? _paging;
    private double _startX, _sampleX, _speed, _offset;
    private ulong _sampleAt;

    private void EnablePicturePaging()
    {
        _pages = [];
        _viewport.PointerPressed += (_, e) =>
        {
            if (_closing || _zoom > 1 || _pinchZoom != null || _paging != null || e.ClickCount != 1 ||
                _settle != null || !e.GetCurrentPoint(_viewport).Properties.IsLeftButtonPressed) return;
            _paging = e.Pointer;
            _sampleAt = e.Timestamp;
            _sampleX = _startX = e.GetPosition(_viewport).X;
            _speed = 0;
        };
        _viewport.PointerMoved += (_, e) =>
        {
            if (_paging != e.Pointer) return;
            double x = e.GetPosition(_viewport).X, delta = x - _startX;
            if (_offset == 0 && Math.Abs(delta) <= 4) return;
            if (e.Pointer.Captured != _viewport) e.Pointer.Capture(_viewport);
            if (e.Timestamp > _sampleAt)
            {
                _speed = 1000 * (x - _sampleX) / (e.Timestamp - _sampleAt);
                _sampleAt = e.Timestamp;
                _sampleX = x;
            }
            TranslatePictures(delta);
            e.Handled = true;
        };
        _viewport.PointerReleased += (_, e) =>
        {
            if (_paging != e.Pointer) return;
            _paging = null;
            if (_offset == 0) return;
            double speed = e.Timestamp - _sampleAt <= 100 ? _speed : 0;
            bool page = Math.Abs(_offset) > _viewport.Bounds.Width / 2 || speed * Math.Sign(_offset) > 600;
            SettlePictures(page ? Index - Math.Sign(_offset) : Index, speed);
            e.Handled = true;
        };
        _viewport.PointerCaptureLost += (_, _) => { if (_paging != null) ResetPaging(); };
        _viewport.SizeChanged += (_, _) => ResetPaging();
        DetachedFromVisualTree += (_, _) => ResetPaging();
    }

    private void MountPictures()
    {
        var pages = _pages!;
        foreach (int key in pages.Keys.Where(key => Math.Abs(key - Index) > 1).ToArray())
        {
            _viewport.Children.Remove(pages[key]);
            pages.Remove(key);
        }
        for (int i = Math.Max(0, Index - 1); i <= Math.Min(Index + 1, _items.Length - 1); i++)
        {
            if (!pages.TryGetValue(i, out var page))
            {
                page = new Border
                {
                    ClipToBounds = true, RenderTransform = new TranslateTransform(),
                    Child = new AttachmentPreviewImage(_items[i].Path, _root, true, _reduced)
                };
                pages.Add(i, page);
                _viewport.Children.Add(page);
            }
            var image = (AttachmentPreviewImage)page.Child!;
            if (i != Index) { image.RenderTransform = null; continue; }
            _image = image;
            image.RenderTransformOrigin = RelativePoint.Center;
            image.RenderTransform = _pictureTransform;
        }
        ResetPaging();
    }

    private void ResetPaging()
    {
        _settle?.Stop();
        _settle = null;
        _paging = null;
        if (_pages != null) TranslatePictures(0);
    }

    private void TranslatePictures(double offset)
    {
        double width = _viewport.Bounds.Width;
        _offset = Math.Clamp(offset, Index + 1 < _items.Length ? -width : 0, Index > 0 ? width : 0);
        foreach (var (index, page) in _pages!)
            ((TranslateTransform)page.RenderTransform!).X = (index - Index) * width + _offset;
    }

    private void SettlePictures(int next, double speed)
    {
        if (_reduced) { Navigate(next); return; }
        double target = (Index - next) * _viewport.Bounds.Width;
        double from = _offset - target;
        long started = Environment.TickCount64;
        _settle = new FrameTimer(this, () =>
        {
            // Critically damped Compose pager spring, stiffness 400.
            double t = (Environment.TickCount64 - started) / 1000d;
            double remaining = (from + (speed + 20 * from) * t) * Math.Exp(-20 * t);
            if (t >= .65 || Math.Abs(remaining) < .2 || Math.Sign(from) != Math.Sign(remaining))
                Navigate(next);
            else TranslatePictures(target + remaining);
        });
        _settle.Start();
    }
}
