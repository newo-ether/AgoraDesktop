using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// ChatBodyPresentation.kt transitions only between the welcome and thread frames.
public sealed class WebChatFrameTransition : IDisposable
{
    private readonly Panel _host;
    private readonly Control _welcome, _thread;
    private readonly ScrollViewer _scroll;
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly SplineEasing _enter = MotionClock.Bezier(.2, .8, .2, 1);
    private readonly ScaleTransform _scale = new();
    private bool _scaleWelcome;
    private readonly Func<bool> _reducedMotion;
    private readonly FrameTimer _clock;
    private bool? _showWelcome;
    private Image? _leaving;
    private RenderTargetBitmap? _bitmap;
    private long _started;
    public bool Active => _clock.IsEnabled;

    public WebChatFrameTransition(Panel host, Control welcome, ScrollViewer thread, Func<bool> reducedMotion)
    {
        _reducedMotion = reducedMotion;
        _host=host; _welcome=welcome; _thread=thread; _scroll=thread;
        // Welcome already sits at chatContentPivotY. Scale around its top centre.
        welcome.RenderTransformOrigin = new RelativePoint(.5, 0, RelativeUnit.Relative);
        welcome.RenderTransform = _scale;
        _clock=new FrameTimer(host, Tick);
    }
    public void Apply(bool welcome, Action update)
    {
        if (_showWelcome==welcome) { update(); return; }
        Clear();
        var previous=_showWelcome;
        _showWelcome=welcome;
        var source=previous==true ? _welcome : _thread;
        if (previous is not null && source.IsVisible && source.Bounds.Width>0 && source.Bounds.Height>0)
        {
            var position=source.TranslatePoint(default,_host)??default;
            _bitmap=new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(source.Bounds.Width),(int)Math.Ceiling(source.Bounds.Height)));
            _bitmap.Render(source);
            _leaving=new Image { Name="ChatFrameExit",Source=_bitmap,Width=source.Bounds.Width,Height=source.Bounds.Height,
                Margin=new Thickness(position.X,position.Y,0,0),HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Top,IsHitTestVisible=false };
            Avalonia.Automation.AutomationProperties.SetAccessibilityView(_leaving,Avalonia.Automation.AccessibilityView.Raw);
            _host.Children.Add(_leaving);
        }
        update();
        _scaleWelcome = welcome && !_reducedMotion();
        if (welcome)
        {
            _scroll.Offset = default;
            _welcome.Opacity = 0;
            _scale.ScaleX = _scale.ScaleY = _scaleWelcome ? .6 : 1;
        }
        else if (previous is not null) _thread.Opacity=0;
        if (previous is null && !welcome) return;
        _started=Stopwatch.GetTimestamp(); _clock.Start();
    }
    private void Tick()
    {
        double elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        double fade = _ease.Ease(Math.Min(1, elapsed / 300));
        if (_leaving is { } image)
        {
            image.Opacity = 1 - fade;
            if (elapsed >= 300) ReleaseSnapshot();
        }
        if (_showWelcome == true)
        {
            _welcome.Opacity = _ease.Ease(Math.Min(1, elapsed / 500));
            if (_scaleWelcome)
                _scale.ScaleX = _scale.ScaleY = .6 + .4 * _enter.Ease(Math.Min(1, elapsed / 700));
        }
        else _thread.Opacity = fade;
        if (elapsed >= (_scaleWelcome ? 700 : _showWelcome == true ? 500 : 300)) Clear();
    }

    private void Clear()
    {
        _clock.Stop();
        _thread.Opacity = _welcome.Opacity = 1;
        _scale.ScaleX = _scale.ScaleY = 1;
        ReleaseSnapshot();
    }

    private void ReleaseSnapshot()
    {
        if (_leaving is { } image) { _host.Children.Remove(image); image.Source=null; _leaving=null; }
        _bitmap?.Dispose(); _bitmap=null;
    }
    public void Dispose()=>Clear();
}
