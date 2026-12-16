using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// Page replacement is paint-only. Retained live controls stay in the normal measured column.
public sealed class WebMessagePagePaint : IDisposable
{
    private readonly Panel _host;
    private readonly ScrollViewer _viewport;
    private readonly FrameTimer _clock;
    private readonly List<(Image Image, RenderTargetBitmap Bitmap)> _exits = new();
    private Control[] _incoming = [];
    private long _started;

    public WebMessagePagePaint(Panel host, ScrollViewer viewport)
    {
        _host=host; _viewport=viewport;
        _clock=new FrameTimer(host, Tick);
    }
    public void Capture(IEnumerable<Control> rows, ISet<string> kept)
    {
        Clear();
        foreach (var row in rows)
        {
            if (kept.Contains(row.Tag as string ?? "") || row.Bounds.Width<=0 || row.Bounds.Height<=0) continue;
            if (row.TranslatePoint(default,_viewport) is not { } inViewport || inViewport.Y+row.Bounds.Height<=0 || inViewport.Y>=_viewport.Bounds.Height) continue;
            if (row.TranslatePoint(default,_host) is not { } position) continue;
            var bitmap=new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(row.Bounds.Width),(int)Math.Ceiling(row.Bounds.Height)));
            bitmap.Render(row);
            var image=new Image { Source=bitmap,Width=row.Bounds.Width,Height=row.Bounds.Height,
                Margin=new Thickness(position.X,position.Y,0,0),HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Top,IsHitTestVisible=false };
            AutomationProperties.SetAccessibilityView(image,AccessibilityView.Raw);
            _host.Children.Add(image); _exits.Add((image,bitmap));
        }
    }
    public void Enter(IEnumerable<Control> rows)
    {
        _incoming=rows.ToArray();
        foreach (var row in _incoming) row.Opacity=0;
        _started=Stopwatch.GetTimestamp(); _clock.Start();
    }
    private void Tick()
    {
        double progress=Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalMilliseconds/180,0,1);
        foreach (var row in _incoming) row.Opacity=progress;
        foreach (var (image,_) in _exits) image.Opacity=1-progress;
        if (progress>=1) Clear();
    }
    private void Clear()
    {
        _clock.Stop();
        foreach (var row in _incoming) row.Opacity=1;
        _incoming=[];
        foreach (var (image,bitmap) in _exits) { _host.Children.Remove(image); image.Source=null; bitmap.Dispose(); }
        _exits.Clear();
    }
    public void Dispose()=>Clear();
}
