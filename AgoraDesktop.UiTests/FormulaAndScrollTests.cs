using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class FormulaAndScrollTests
{
    public static async Task CheckFormulaAndScrollAsync()
    {
        static double Width(string latex, bool display = true)
        {
            var formula = new DesktopFormula(latex, latex, display);
            if (formula.HasError) throw new InvalidOperationException("Failed to render " + latex);
            formula.Measure(Size.Infinity);
            return formula.DesiredSize.Width;
        }

        if (OperatingSystem.IsLinux() && DesktopPlatform.Current.ChineseFormulaFonts.Any(File.Exists))
        {
            var sample = new CSharpMath.Avalonia.MathPainter();
            FormulaFonts.Apply(sample, @"\text{体积}");
            Check(sample.LocalTypefaces.Any(face => face.GetGlyphIndex('体') != 0 && face.GetGlyphIndex('积') != 0),
                "CJK formula uses real glyphs from the installed font collection");
        }
        const string prefix = @"\frac{1}{1-x}=\frac{1+x}{1-x^2}=";
        const string left = @"\frac{1}{1-x^2}", right = @"\frac{x}{1-x^2}";
        const string first = @"\underbrace{" + left + @"}_{\text{偶}}";
        const string second = @"\underbrace{" + right + @"}_{\text{奇}}";
        double extra = Width(first) - Width(left);
        Check(extra > 1 && Width(prefix + first + "+" + second) >= Width(prefix + left + "+" + right) + 2 * extra - 2,
            "both underbraces reserve their full width around the plus sign");
        Check(Width(@"\underbrace{x}_{abcdefghijk}", false) >= Width(@"\scriptstyle abcdefghijk", false),
            "a wide inline annotation fits its formula");
        Check(Width(@"\boxed{\frac{" + first + "}{y}}") > Width(@"\boxed{\frac{" + left + "}{y}}"),
            "a nested underbrace contributes to fraction and frame width");

        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        for (int i = 0; i < 12; i++) strip.Children.Add(new Button { Width = 88, Height = 72 });
        var viewer = new ScrollViewer { Content = strip, Width = 420, Height = 90,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var host = new Window { Content = viewer, Width = 530, Height = 150, ShowInTaskbar = false };
        host.Show();
        try
        {
            host.UpdateLayout();
            var bar = viewer.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Orientation.Horizontal);
            var track = bar.GetVisualDescendants().OfType<Track>().Single();
            var thumb = track.Thumb!;
            var pointer = new Pointer(77, PointerType.Mouse, true);
            var start = thumb.TranslatePoint(new Point(8, thumb.Bounds.Height / 2), host)!.Value;
            thumb.RaiseEvent(new PointerPressedEventArgs(thumb, pointer, host, start, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            // Slow moves expose accumulated Thumb.Bounds drift that a single large drag hides.
            for (int x = 2; x <= 50; x += 2)
            {
                thumb.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, thumb, pointer, host,
                    start + new Vector(x, 0), (ulong)x,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                host.UpdateLayout();
                if (Math.Abs(viewer.Offset.X - track.ValueFromDistance(x, 0)) > 1)
                    throw new InvalidOperationException($"Horizontal drag lost at {x}, offset {viewer.Offset.X}");
            }
            thumb.RaiseEvent(new PointerReleasedEventArgs(thumb, pointer, host, start + new Vector(50, 0), 51,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            await Task.Delay(200);
            Check(viewer.Offset.X > 0 && Math.Abs(viewer.Offset.X - track.ValueFromDistance(50, 0)) < 1,
                "attachment strip follows slow thumb drags and retains the offset after release");
        }
        finally { host.Close(); }
    }
}
