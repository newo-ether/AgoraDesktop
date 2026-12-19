using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

// Hand-drawn voice glyphs ported from Agora's Compose icons instead of Material's microphone:
// ComposerMicGlyph (composer), AgoraMicGlyph (settings rows, hollow or filled body) and
// VoiceWaveformGlyph. Geometry stays in Compose's 24 unit box and scales with the control.
public sealed class ComposerMicGlyph : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<ComposerMicGlyph>();

    private const double GlyphSize = 26;
    private const double Units = 24;

    public ComposerMicGlyph()
    {
        Width = Height = GlyphSize;
        IsHitTestVisible = false;
    }

    static ComposerMicGlyph() => AffectsRender<ComposerMicGlyph>(ForegroundProperty);

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Foreground is not { } brush) return;
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        double originX = (Bounds.Width - size) / 2, originY = (Bounds.Height - size) / 2;
        double d = size / Units;
        var pen = new Pen(brush, 1.45 * d) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        double centerX = originX + 12 * d;
        double bodyTop = originY + 4.85 * d;
        double bodyWidth = 6.4 * d, bodyHeight = 10.6 * d;
        context.DrawRectangle(null, pen,
            new Rect(centerX - bodyWidth / 2, bodyTop, bodyWidth, bodyHeight), bodyWidth / 2, bodyWidth / 2);
        // Cradle arc concentric with the body's bottom cap, so the gap stays even all the way round.
        double cradleRadius = 6.3 * d;
        double cradleCenterY = bodyTop + bodyHeight - bodyWidth / 2;
        Point At(double degrees)
        {
            double radians = degrees * Math.PI / 180;
            return new Point(centerX + cradleRadius * Math.Cos(radians), cradleCenterY + cradleRadius * Math.Sin(radians));
        }
        var cradle = new StreamGeometry();
        using (var path = cradle.Open())
        {
            path.BeginFigure(At(15), false);
            path.ArcTo(At(165), new Size(cradleRadius, cradleRadius), 0, false, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, cradle);
        double stemTop = cradleCenterY + cradleRadius;
        context.DrawLine(pen, new Point(centerX, stemTop), new Point(centerX, stemTop + 1.8 * d));
    }

    protected override Size MeasureOverride(Size availableSize) => new(GlyphSize, GlyphSize);
}

// AgoraMicIcon / AgoraMicFilledIcon: hollow or solid capsule body, concentric cradle and stem.
public sealed class AgoraMicGlyph : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<AgoraMicGlyph>();
    public static readonly StyledProperty<bool> FilledProperty =
        AvaloniaProperty.Register<AgoraMicGlyph, bool>(nameof(Filled));

    private const double Units = 24;

    public AgoraMicGlyph()
    {
        Width = Height = Units;
        IsHitTestVisible = false;
    }

    static AgoraMicGlyph() => AffectsRender<AgoraMicGlyph>(ForegroundProperty, FilledProperty);

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public bool Filled { get => GetValue(FilledProperty); set => SetValue(FilledProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Foreground is not { } brush) return;
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        double ox = (Bounds.Width - size) / 2, oy = (Bounds.Height - size) / 2;
        double d = size / Units;
        Point P(double x, double y) => new(ox + x * d, oy + y * d);
        var pen = new Pen(brush, 2 * d) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (Filled)
        {
            // Solid capsule body: width 7.6 (8.2..15.8), height 12.0 (2.6..14.6), corner radius 3.8.
            var body = new StreamGeometry();
            using (var path = body.Open())
            {
                path.BeginFigure(P(12, 2.6), true);
                path.ArcTo(P(15.8, 6.4), new Size(3.8 * d, 3.8 * d), 0, false, SweepDirection.Clockwise);
                path.LineTo(P(15.8, 10.8));
                path.ArcTo(P(8.2, 10.8), new Size(3.8 * d, 3.8 * d), 0, false, SweepDirection.Clockwise);
                path.LineTo(P(8.2, 6.4));
                path.ArcTo(P(12, 2.6), new Size(3.8 * d, 3.8 * d), 0, false, SweepDirection.Clockwise);
                path.EndFigure(true);
            }
            context.DrawGeometry(brush, null, body);
        }
        else
        {
            // Hollow capsule with the same outer silhouette (8.2..15.8 x 2.6..14.6), 2 unit stroke.
            var body = new StreamGeometry();
            using (var path = body.Open())
            {
                path.BeginFigure(P(12, 3.6), true);
                path.ArcTo(P(14.8, 6.4), new Size(2.8 * d, 2.8 * d), 0, false, SweepDirection.Clockwise);
                path.LineTo(P(14.8, 10.8));
                path.ArcTo(P(9.2, 10.8), new Size(2.8 * d, 2.8 * d), 0, false, SweepDirection.Clockwise);
                path.LineTo(P(9.2, 6.4));
                path.ArcTo(P(12, 3.6), new Size(2.8 * d, 2.8 * d), 0, false, SweepDirection.Clockwise);
                path.EndFigure(true);
            }
            context.DrawGeometry(null, pen, body);
        }
        // Cradle arc: centre (12, 10.8), radius 6.7, 12deg..168deg.
        var cradle = new StreamGeometry();
        using (var path = cradle.Open())
        {
            path.BeginFigure(P(18.554, 12.193), false);
            path.ArcTo(P(5.446, 12.193), new Size(6.7 * d, 6.7 * d), 0, false, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, cradle);
        context.DrawLine(pen, P(12, 17.5), P(12, 20.5));
    }

    protected override Size MeasureOverride(Size availableSize) => new(Units, Units);
}

// VoiceWaveformIcon: four vertical round-cap bars, short / tallest / medium / short.
public sealed class VoiceWaveformGlyph : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<VoiceWaveformGlyph>();

    private const double Units = 24;
    private static readonly (double X, double Top, double Bottom)[] Bars =
    [
        (5.25, 10.25, 13.75),
        (9.75, 5.2, 18.8),
        (14.25, 7.75, 16.25),
        (18.75, 10.75, 13.25),
    ];

    public VoiceWaveformGlyph()
    {
        Width = Height = Units;
        IsHitTestVisible = false;
    }

    static VoiceWaveformGlyph() => AffectsRender<VoiceWaveformGlyph>(ForegroundProperty);

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Foreground is not { } brush) return;
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        double ox = (Bounds.Width - size) / 2, oy = (Bounds.Height - size) / 2;
        double d = size / Units;
        var pen = new Pen(brush, 2.4 * d) { LineCap = PenLineCap.Round };
        foreach (var (x, top, bottom) in Bars)
            context.DrawLine(pen, new Point(ox + x * d, oy + top * d), new Point(ox + x * d, oy + bottom * d));
    }

    protected override Size MeasureOverride(Size availableSize) => new(Units, Units);
}
