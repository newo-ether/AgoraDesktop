using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Skia.Helpers;
using SkiaSharp;

namespace AgoraDesktop;

// An outgoing page can be recycled before its transition finishes. Keep its
// drawing commands, not its live controls or a bitmap tied to one monitor.
internal sealed class TransitionPicture : Control, IDisposable
{
    private SKPicture? _content;

    internal TransitionPicture(Control source)
    {
        Width = source.Bounds.Width;
        Height = source.Bounds.Height;
        IsHitTestVisible = false;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, (float)Width, (float)Height));
        DrawingContextHelper.RenderAsync(canvas, source, new Rect(source.Bounds.Size), new Vector(96, 96))
            .GetAwaiter().GetResult();
        _content = recorder.EndRecording();
    }

    public override void Render(DrawingContext context)
    {
        if (_content == null) return;
        // Give the queued draw its own native reference so recycling the control
        // cannot release a picture that is still in flight on the render thread.
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, (float)Width, (float)Height));
        canvas.DrawPicture(_content);
        context.Custom(new CrossfadeSurface.Blend(new Rect(Bounds.Size), recorder.EndRecording()));
    }

    public void Dispose()
    {
        _content?.Dispose();
        _content = null;
    }
}
