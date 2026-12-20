using System;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Skia.Helpers;
using SkiaSharp;

namespace AgoraDesktop;

// Wrap a dedicated stack of overlapping alternatives. Layout, input, animation
// clocks and accessibility stay with the live controls. Only their paint changes.
public class CrossfadeSurface : Decorator
{
    private bool _fallback;
    internal bool IsBlending { get; private set; }

    public CrossfadeSurface()
    {
        // LCD subpixel coverage cannot be composited onto transparent layers.
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
    }

    public CrossfadeSurface(Panel layers) : this() => Child = layers;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ChildProperty) return;
        if (change.OldValue is Panel old)
        {
            old.Children.CollectionChanged -= LayersChanged;
            foreach (var item in old.Children) item.PropertyChanged -= LayerChanged;
            old.Opacity = 1;
        }
        if (Child is Panel panel)
        {
            panel.Children.CollectionChanged += LayersChanged;
            foreach (var item in panel.Children) Watch(item);
        }
        Refresh();
    }

    private void Watch(Control layer)
    {
        RenderOptions.SetRequiresFullOpacityHandling(layer, true);
        layer.PropertyChanged += LayerChanged;
    }

    private void LayersChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.OldItems != null)
            foreach (Control item in args.OldItems) item.PropertyChanged -= LayerChanged;
        if (args.NewItems != null)
            foreach (Control item in args.NewItems) Watch(item);
        Refresh();
    }

    private void LayerChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == OpacityProperty || change.Property == IsVisibleProperty) Refresh();
        else if (IsBlending && change.Property == BoundsProperty) InvalidateVisual();
    }

    private void Refresh()
    {
        int active = 0;
        if (!_fallback && Child is Panel layers)
            foreach (var layer in layers.Children)
                if (layer.IsVisible && layer.Opacity > 0) active++;
        if (active < 2 && !IsBlending) return;
        IsBlending = active >= 2;
        if (Child is Panel panel) panel.Opacity = IsBlending ? 0 : 1;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!IsBlending || Child is not Panel panel || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var rect = new Rect(Bounds.Size);
        var box = new SKRect(0, 0, (float)rect.Width, (float)rect.Height);
        // Record vector commands in DIPs on the UI thread. The compositor supplies
        // the device transform exactly once, even if the window changes monitors.
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(box);
        using var add = new SKPaint { BlendMode = SKBlendMode.Plus };
        bool first = true;
        foreach (var child in panel.Children)
        {
            if (!(child.Opacity > 0) || !child.IsVisible || child.Bounds.Size == default) continue;
            int save = first ? canvas.Save() : canvas.SaveLayer(box, add);
            var clip = new Rect(-panel.Bounds.X - child.Bounds.X, -panel.Bounds.Y - child.Bounds.Y, rect.Width, rect.Height);
            // Avalonia 12.1.2 records synchronously and returns Task.CompletedTask.
            DrawingContextHelper.RenderAsync(canvas, child, clip, new Vector(96, 96)).GetAwaiter().GetResult();
            canvas.RestoreToCount(save);
            first = false;
        }
        context.Custom(new Blend(rect, recorder.EndRecording(), UseNativeOpacity));
    }

    private void UseNativeOpacity()
    {
        _fallback = true;
        Refresh();
    }

    internal sealed class Blend(Rect bounds, SKPicture content, Action? fallback = null) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() => content.Dispose();
        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                if (fallback != null) Avalonia.Threading.Dispatcher.UIThread.Post(fallback);
                return;
            }
            using var lease = feature.Lease();
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(255 * lease.CurrentOpacity)) };
            var canvas = lease.SkCanvas;
            var box = new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height);
            // Plus must never include the page background. Composite the summed
            // premultiplied coverage onto the page once, including ancestor alpha.
            int save = canvas.SaveLayer(box, paint);
            try { canvas.DrawPicture(content); }
            finally { canvas.RestoreToCount(save); }
        }
    }
}
