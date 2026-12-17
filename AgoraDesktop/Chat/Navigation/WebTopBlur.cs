using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace AgoraDesktop;

// Each CSS backdrop-filter reads the already painted background, including earlier blur bands.
public sealed class WebTopBlur : Control
{
    public WebTopBlur() { Height = 180; IsHitTestVisible = false; ClipToBounds = true; }

    public override void Render(DrawingContext context) => context.Custom(new Backdrop(new Rect(Bounds.Size)));

    private sealed class Backdrop(Rect bounds) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.SkSurface is not { } surface) return;
            var canvas = lease.SkCanvas;
            var box = new SKRect(0,0,(float)bounds.Width,(float)bounds.Height);
            canvas.Save();
            canvas.ClipRect(box);
            var matrix = canvas.TotalMatrix;
            double scale = Math.Sqrt(matrix.ScaleX * matrix.ScaleX + matrix.SkewY * matrix.SkewY);
            int[] heights = [150, 112, 75, 38];
            float[] radii = [1, 2, 3, 5];
            for (int i = 0; i < heights.Length; i++)
            {
                var band = matrix.MapRect(new SKRect(0, 0, (float)bounds.Width, heights[i]));
                int saved = canvas.Save();
                canvas.ResetMatrix();
                canvas.ClipRect(band);
                using var snapshot = surface.Snapshot();
                if (snapshot is null) { canvas.RestoreToCount(saved); continue; }
                using var composite = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(255 * lease.CurrentOpacity)) };
                canvas.SaveLayer(band, composite);
                using var filter = SKImageFilter.CreateBlur((float)(radii[i] * scale), (float)(radii[i] * scale));
                using var paint = new SKPaint { ImageFilter = filter };
                canvas.DrawImage(snapshot, 0, 0, paint);
                using var mask = SKShader.CreateLinearGradient(new SKPoint(band.MidX, band.Top), new SKPoint(band.MidX, band.Bottom),
                    [SKColors.Black, SKColors.Black, SKColors.Transparent], [0, .5f, 1], SKShaderTileMode.Clamp);
                using var maskPaint = new SKPaint { Shader = mask, BlendMode = SKBlendMode.DstIn };
                canvas.DrawRect(band, maskPaint);
                canvas.RestoreToCount(saved);
            }
            canvas.Restore();
        }
    }
}
