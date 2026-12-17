using System;
using System.Drawing;
using CSharpMath.Display;
using CSharpMath.Display.Displays;
using CSharpMath.Atom;
using CSharpMath.Atom.Atoms;
using CSharpMath.Avalonia;
using CSharpMath.Display.FrontEnd;
using CSharpMath.Rendering.BackEnd;

namespace AgoraDesktop;

// KaTeX's \boxed is a frame around display-style math, including in a text line.
// Keep it in the math tree so fractions, scripts and surrounding terms share
// their normal layout. A private named color distinguishes frames from fills.
internal static class BoxedMath
{
    private static readonly Color Frame = Color.FromName("AgoraMathFrame");

    public static void Register() =>
        LaTeXSettings.Commands.Add(@"\boxed", (parser, _, _) =>
        {
            parser.SkipSpaces();
            if (!parser.HasCharacters) return LaTeXSettings.Err("Missing argument for \\boxed");
            return parser.ReadArgument().Bind(body => LaTeXSettings.Ok(new Inner(
                Boundary.Empty, new MathList(new ColorBox(Frame, body)), Boundary.Empty)));
        });

    public static void Prepare(MathList list, MathPainter painter, float em)
    {
        foreach (var atom in list.Atoms)
        {
            if (atom.Subscript.Count > 0) Prepare(atom.Subscript, painter, em);
            if (atom.Superscript.Count > 0) Prepare(atom.Superscript, painter, em);
            if (atom is IMathListContainer container)
                foreach (var child in container.InnerLists) Prepare(child, painter, em);
            if (atom is not ColorBox box || box.Color != Frame) continue;

            var body = box.InnerList;
            var inner = new MathPainter { FontSize = painter.FontSize, LocalTypefaces = painter.LocalTypefaces,
                LineStyle = LineStyle.Display, Content = body };
            var bounds = inner.Measure();
            // Empty raised lists are zero-width struts. They reserve the border
            // and padding in the parent layout without drawing extra glyphs.
            float pad = .34f * em;
            body.Insert(0, new Style(LineStyle.Display));
            body.Insert(1, new RaiseBox(Length.Point * (pad - bounds.Top), new MathList()));
            body.Insert(2, new Space(Length.Point * pad));
            float overhang = inner.Display is { } display ? Math.Max(0, RightEdge(display) - bounds.Width) : 0;
            body.Add(new Space(Length.Point * (pad + overhang)));
            body.Add(new RaiseBox(Length.Point * (-bounds.Bottom - pad), new MathList()));
        }
    }

    // Aligned cells can have a positive origin which ListDisplay.Width omits.
    private static float RightEdge(IDisplay<Fonts, Glyph> display)
    {
        float right = display.Width;
        if (display is ListDisplay<Fonts, Glyph> list)
            foreach (var child in list.Displays) right = Math.Max(right, child.Position.X + RightEdge(child));
        return right;
    }

    public static void Draw(MathPainter painter, AvaloniaCanvas canvas, float baseline, float em)
    {
        if (painter.Display is not { } display) return;
        canvas.Save();
        try
        {
            canvas.Scale(1, -1);
            canvas.DefaultColor = painter.WrapColor(painter.TextColor);
            display.Position = new PointF(0, -baseline);
            display.Draw(new FrameContext(canvas, .04f * em));
        }
        finally { canvas.Restore(); }
    }

    private sealed class FrameContext(AvaloniaCanvas canvas, float stroke)
        : GraphicsContext(canvas, null), IGraphicsContext<Fonts, Glyph>
    {
        void IGraphicsContext<Fonts, Glyph>.FillRect(RectangleF rect, Color color)
        {
            if (color != Frame) { base.FillRect(rect, color); return; }

            canvas.CurrentColor = null;
            canvas.FillRect(rect.Left, rect.Top, rect.Width, stroke);
            canvas.FillRect(rect.Left, rect.Bottom - stroke, rect.Width, stroke);
            canvas.FillRect(rect.Left, rect.Top, stroke, rect.Height);
            canvas.FillRect(rect.Right - stroke, rect.Top, stroke, rect.Height);
        }
    }
}
