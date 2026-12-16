using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CSharpMath.Avalonia;

namespace AgoraDesktop;

// CSharpMath owns TeX parsing and layout; this control supplies only intrinsic size and theme paint.
public sealed class DesktopFormula : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<DesktopFormula>();
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    private readonly MathPainter painter;
    private readonly float baseline;
    private readonly Size size;
    public string OriginalSource { get; }
    public bool Display { get; }
    public bool HasError { get; }

    public DesktopFormula(string formula, string original, bool display)
    {
        OriginalSource = original; Display = display; Name = "MarkdownFormula";
        IsHitTestVisible = false;
        painter = new MathPainter { FontSize = 20, LineStyle = display ? CSharpMath.Atom.LineStyle.Display : CSharpMath.Atom.LineStyle.Text,
            DisplayErrorInline = false, LaTeX = formula };
        try
        {
            var bounds = painter.Measure();
            HasError = painter.ErrorMessage is not null || bounds.Width <= 0 || bounds.Height <= 0;
            baseline = -bounds.Top + 2;
            size = new Size(Math.Ceiling(bounds.Width) + 4, Math.Ceiling(bounds.Height) + 4);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IndexOutOfRangeException or NotSupportedException)
        { HasError = true; }
        this.Bind(ForegroundProperty, this.GetResourceObservable("OnSurface"));
        PropertyChanged += (_, change) => { if (change.Property == ForegroundProperty) InvalidateVisual(); };
        Avalonia.Automation.AutomationProperties.SetName(this, original);
    }

    protected override Size MeasureOverride(Size availableSize) => size;

    public override void Render(DrawingContext context)
    {
        if (HasError) return;
        painter.TextColor = Foreground is ISolidColorBrush color ? color.Color : Colors.Black;
        painter.Draw(new AvaloniaCanvas(context, Bounds.Size), 2, baseline);
    }
}
