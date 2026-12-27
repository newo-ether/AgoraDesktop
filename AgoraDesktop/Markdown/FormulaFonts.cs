using System;
using System.IO;
using System.Linq;
using CSharpMath.Avalonia;
using CSharpMath.Rendering.BackEnd;
using Typography.OpenFont;

namespace AgoraDesktop;

internal static class FormulaFonts
{
    // CSharpMath draws glyph outlines itself and does not inherit Avalonia's
    // font fallback for Chinese labels inside \text{...}.
    private static readonly Lazy<Typeface[]> Chinese = new(LoadChinese);

    public static void Apply(MathPainter painter, string formula)
    {
        if (formula.AsSpan().IndexOfAnyInRange('\u2e80', '\uffef') >= 0 &&
            Chinese.Value.Length > 0)
            painter.LocalTypefaces = Chinese.Value;
    }

    private static Typeface[] LoadChinese()
    {
        foreach (string file in DesktopPlatform.Current.ChineseFormulaFonts)
        {
            if (!File.Exists(file)) continue;
            try
            {
                int offset = 0;
                if (Path.GetExtension(file).Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                {
                    // Member order differs across distributions and font versions.
                    using var index = File.OpenRead(file);
                    var info = new OpenFontReader().ReadPreview(index);
                    if (info is not { IsFontCollection: true, MemberCount: > 0 and <= 128 }) continue;
                    var chinese = Enumerable.Range(0, info.MemberCount).Select(info.GetMember)
                        .FirstOrDefault(f => f.PostScriptName?.StartsWith("NotoSansCJKsc", StringComparison.OrdinalIgnoreCase) == true);
                    if (chinese == null) continue;
                    offset = chinese.ActualStreamOffset;
                }
                using var stream = File.OpenRead(file);
                if (new OpenFontReader().Read(stream, offset) is { } face && face.GetGlyphIndex('中') != 0)
                    // Local faces precede the defaults. Preserve math glyph priority.
                    return Fonts.GlobalTypefaces.Append(face).ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                ArgumentException or InvalidOperationException or NotSupportedException or IndexOutOfRangeException or OverflowException) { }
        }
        return [];
    }
}
