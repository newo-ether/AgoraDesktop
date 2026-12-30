using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

// SVG paths retain their source viewBox, including its empty space around the drawing.
public sealed class MaterialIcon : Control
{
    internal static MaterialIcon Create(string geometry, int size, double viewport = 24) =>
        new() { Data = StreamGeometry.Parse(geometry), Width = size, Height = size, Viewport = viewport };

    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<MaterialIcon, Geometry?>(nameof(Data));
    public static readonly StyledProperty<double> ViewportProperty =
        AvaloniaProperty.Register<MaterialIcon, double>(nameof(Viewport), 24);
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<MaterialIcon>();

    static MaterialIcon() => AffectsRender<MaterialIcon>(DataProperty, ViewportProperty, ForegroundProperty);

    public MaterialIcon() => UseLayoutRounding = false;

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Viewport { get => GetValue(ViewportProperty); set => SetValue(ViewportProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Data is null || Viewport <= 0) return;
        double scale = System.Math.Min(Bounds.Width, Bounds.Height) / Viewport;
        using (context.PushTransform(Matrix.CreateTranslation((Bounds.Width - Viewport * scale) / 2,
            (Bounds.Height - Viewport * scale) / 2)))
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawGeometry(Foreground, null, Data);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Viewport, Viewport);
}
