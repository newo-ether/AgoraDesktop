using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// messages.js animates only welcome/thread frame changes, never thread/thread navigation.
public sealed class WebChatFrameTransition : IDisposable
{
    private readonly Panel _host;
    private readonly Control _welcome, _thread;
    private readonly ScrollViewer _scroll;
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly FrameTimer _clock;
    private bool? _showWelcome;
    private Image? _leaving;
    private RenderTargetBitmap? _bitmap;
    private long _started;
    public bool Active => _clock.IsEnabled;

    public WebChatFrameTransition(Panel host, Control welcome, ScrollViewer thread)
    {
        _host=host; _welcome=welcome; _thread=thread; _scroll=thread;
        _clock=new FrameTimer(host, Tick);
    }
    public void Apply(bool welcome,Action update)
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
        if (welcome) _scroll.Offset=default;
        else if (previous is not null) _thread.Opacity=0;
        if (previous is null) return;
        _started=Stopwatch.GetTimestamp(); _clock.Start();
    }
    private void Tick()
    {
        double elapsed=Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalMilliseconds/300,0,1);
        double progress=_ease.Ease(elapsed);
        if (_leaving is { } image) image.Opacity=1-progress;
        if (_showWelcome==false) _thread.Opacity=progress;
        if (elapsed>=1) Clear();
    }
    private void Clear()
    {
        _clock.Stop(); _thread.Opacity=1;
        if (_leaving is { } image) { _host.Children.Remove(image); image.Source=null; _leaving=null; }
        _bitmap?.Dispose(); _bitmap=null;
    }
    public void Dispose()=>Clear();
}
