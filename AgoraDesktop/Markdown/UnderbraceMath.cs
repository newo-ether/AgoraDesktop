using System;
using CSharpMath.Atom;
using CSharpMath.Atom.Atoms;
using CSharpMath.Avalonia;
using CSharpMath.Display;
using CSharpMath.Display.Displays;
using CSharpMath.Rendering.BackEnd;

namespace AgoraDesktop;

internal static class UnderbraceMath
{
    public static void Prepare(MathList list, MathPainter painter) =>
        Prepare(list, new Fonts(painter.LocalTypefaces, painter.FontSize), painter.LineStyle);

    private static void Prepare(MathList list, Fonts fonts, LineStyle style)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var atom = list[i];
            if (atom is Style change) { style = change.LineStyle; continue; }
            var script = style < LineStyle.Script ? LineStyle.Script : LineStyle.ScriptScript;
            if (atom.Subscript.Count > 0) Prepare(atom.Subscript, fonts, script);
            if (atom.Superscript.Count > 0) Prepare(atom.Superscript, fonts, script);
            if (atom is IMathListContainer container)
            {
                var nested = atom is Fraction && style < LineStyle.ScriptScript ? style + 1 : style;
                foreach (var child in container.InnerLists) Prepare(child, fonts, nested);
            }
            if (atom is not UnderAnnotation brace) continue;
            // UnderList is not part of IMathListContainer.InnerLists.
            if (brace.UnderList is { Count: > 0 } label) Prepare(label, fonts, script);
            list[i] = ReserveWidth(brace, fonts, style);
        }
    }

    private static MathAtom ReserveWidth(UnderAnnotation brace, Fonts fonts, LineStyle style)
    {
        // CSharpMath advances by Inner.Width, but centers both the body and label on
        // the (often wider) glyph. Reserve the whole group before laying out siblings.
        var line = Typesetter.CreateLine(new MathList(brace), fonts, TypesettingContext.Instance, style);
        if (line.Displays[0] is not UnderAnnotationDisplay<Fonts, Glyph> display) return brace;
        float glyph = display.AnnotationGlyph.Width;
        float width = Math.Max(Math.Max(glyph, display.Inner.Width), display.UnderList?.Width ?? 0);
        if (width <= display.Width && width <= glyph) return brace;

        // ListDisplay measures from first to last display, excluding bare outer spaces.
        // Empty raised lists anchor both ends without changing the chosen brace glyph.
        float left = (width - glyph) / 2;
        var body = new MathList(new RaiseBox(Length.Point * 0, new MathList()),
            new Space(Length.Point * left), brace, new Space(Length.Point * (width - left - display.Width)),
            new RaiseBox(Length.Point * 0, new MathList()));
        var group = new Inner(Boundary.Empty, body, Boundary.Empty);
        group.Superscript.Append(brace.Superscript);
        brace.Superscript.Clear();
        return group;
    }
}
