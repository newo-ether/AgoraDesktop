using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// The transparent hit surface keeps links and text from replacing the mouse cursor.
// Only the OS draws the indicator, so nothing stays behind at the click position.
internal sealed class AutoScrollCursor : Border
{
    private readonly Cursor?[] _cursors = new Cursor?[3];
    internal int Direction { get; private set; }

    public AutoScrollCursor()
    {
        Name = "AutoScrollCursor";
        IsVisible = false;
        Background = Brushes.Transparent;
        ZIndex = 40;
    }

    internal void ShowDirection(int direction)
    {
        if (IsVisible && Direction == direction) return;
        Direction = direction;
        ref var cursor = ref _cursors[direction + 1];
        if (cursor == null)
        {
            using var bitmap = RenderCursor(direction, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
            int center = bitmap.PixelSize.Width / 2;
            cursor = new Cursor(bitmap, new PixelPoint(center, center));
        }
        Cursor = cursor;
        IsVisible = true;
    }

    internal void Reset()
    {
        IsVisible = false;
        Cursor = null;
        foreach (var cursor in _cursors) cursor?.Dispose();
        Array.Clear(_cursors);
    }

    internal RenderTargetBitmap RenderCursor(int direction, double scale)
    {
        int center = (int)Math.Ceiling(18 * scale);
        var bitmap = new RenderTargetBitmap(new PixelSize(center * 2, center * 2));
        using var dc = bitmap.CreateDrawingContext();
        using var offset = dc.PushTransform(Matrix.CreateTranslation(center, center));
        using var zoom = dc.PushTransform(Matrix.CreateScale(scale, scale));
        IBrush Brush(string key) => (IBrush)this.FindResource(key)!;
        var ink = Brush("OnSurface");
        var surface = Brush("SurfaceHigh");
        if (direction == 0)
        {
            dc.DrawEllipse(surface, new Pen(Brush("OutlineVariant")), default, 16.5, 16.5);
            dc.DrawEllipse(ink, null, default, 2, 2);
            Chevron(-7, -1, 5, 3.25, 1.85);
            Chevron(7, 1, 5, 3.25, 1.85);
        }
        else Chevron(0, direction, 7.5, 4.8, 2.5);
        return bitmap;

        void Chevron(double y, int sign, double halfWidth, double rise, double stroke)
        {
            var path = new StreamGeometry();
            double edge = y - sign * rise / 2;
            using (var g = path.Open())
            {
                g.BeginFigure(new Point(-halfWidth, edge), false);
                g.LineTo(new Point(0, y + sign * rise / 2));
                g.LineTo(new Point(halfWidth, edge));
                g.EndFigure(false);
            }
            // A fine counterstroke keeps the arrow legible over pictures and text.
            if (direction != 0) Draw(surface, stroke + 2);
            Draw(ink, stroke);
            void Draw(IBrush brush, double width) => dc.DrawGeometry(null,
                new Pen(brush, width, null, PenLineCap.Round, PenLineJoin.Round), path);
        }
    }
}
