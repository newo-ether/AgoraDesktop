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
        if (OperatingSystem.IsWindows() && formula.AsSpan().IndexOfAnyInRange('\u2e80', '\uffef') >= 0 &&
            Chinese.Value.Length > 0)
            painter.LocalTypefaces = Chinese.Value;
    }

    private static Typeface[] LoadChinese()
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (string.IsNullOrEmpty(folder)) return [];
        foreach (string name in new[] { "Deng.ttf", "simhei.ttf", "NotoSansSC-VF.ttf" })
        {
            string file = Path.Combine(folder, name);
            if (!File.Exists(file)) continue;
            try
            {
                using var stream = File.OpenRead(file);
                if (new OpenFontReader().Read(stream) is { } face)
                    // Local faces precede the defaults. Preserve math glyph priority.
                    return Fonts.GlobalTypefaces.Append(face).ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                ArgumentException or InvalidOperationException or NotSupportedException) { }
        }
        return [];
    }
}
