using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// interaction.js measures both faces and interpolates the enclosing card, not its content.
public sealed class InteractionCardPanel : Panel
{
    private readonly Border _surface;
    private readonly Faces _faces;
    private readonly bool _reducedMotion;
    private FrameTimer? _motion;
    private double _fold;
    internal bool Expanded { get; private set; }
    private double _fullWidth;

    public InteractionCardPanel(Control full, Button capsule, Button minimize, bool folded, bool reducedMotion)
    {
        Name = "InteractionCard";
        HorizontalAlignment = HorizontalAlignment.Center;
        _reducedMotion = reducedMotion;
        Expanded = !folded;
        _fold = folded ? 1 : 0;
        // The fold clock writes opacity every frame. A second Material button
        // transition would keep restarting and leave an empty pill after folding.
        capsule.Transitions = [];
        minimize.Transitions = [];
        _faces = new Faces(full, capsule, minimize);
        _surface = new Border { Name = "InteractionSurface", CornerRadius = new CornerRadius(24), BoxShadow = BoxShadows.Parse("0 2 3 0 #4D000000, 0 6 10 4 #26000000"),
            Child = new Border { CornerRadius = new CornerRadius(24), ClipToBounds = true, Child = _faces } };
        _surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceHigh"));
        Children.Add(_surface);
        Draw();
        DetachedFromVisualTree += (_, _) => _motion?.Stop();
    }

    public void SetFolded(bool folded)
    {
        Expanded = !folded;
        _motion?.Stop();
        _faces.Full.IsHitTestVisible = _faces.Minimize.IsHitTestVisible = !folded;
        _faces.Capsule.IsHitTestVisible = folded;
        double from = _fold, target = folded ? 1 : 0;
        if (_reducedMotion) { _fold = target; Draw(); return; }
        var start = DateTime.UtcNow;
        var easing = MotionClock.Standard;
        _motion = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 320);
            _fold = from + (target - from) * easing.Ease(elapsed);
            Draw();
            if (elapsed >= 1) _motion?.Stop();
        });
        _motion.Start();
    }

    private void Draw()
    {
        _faces.Full.Opacity = _faces.Minimize.Opacity = Math.Max(0, 1 - _fold * 2);
        _faces.Capsule.Opacity = Math.Max(0, _fold * 2 - 1);
        _faces.Full.IsHitTestVisible = _faces.Minimize.IsHitTestVisible = _fold == 0;
        _faces.Capsule.IsHitTestVisible = _fold == 1;
        _faces.Fold = _fold;
        _faces.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width)) _fullWidth = availableSize.Width;
        _faces.FullWidth = _fullWidth;
        _surface.Measure(new Size(_fullWidth, double.PositiveInfinity));
        return _surface.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _surface.Arrange(new Rect(finalSize));
        return finalSize;
    }

    private sealed class Faces : Panel
    {
        public Control Full { get; }
        public Button Capsule { get; }
        public Button Minimize { get; }
        private double _fullWidth;
        public double FullWidth
        {
            get => _fullWidth;
            set
            {
                if (_fullWidth == value) return;
                _fullWidth = value;
                InvalidateMeasure();
            }
        }
        public double Fold { get; set; }
        public double FullHeight { get; private set; }
        public Faces(Control full, Button capsule, Button minimize)
        {
            Full = full; Capsule = capsule; Minimize = minimize;
            Children.Add(full); Children.Add(capsule); Children.Add(minimize);
        }
        protected override Size MeasureOverride(Size availableSize)
        {
            Full.Measure(new Size(FullWidth, double.PositiveInfinity));
            FullHeight = Full.DesiredSize.Height;
            Capsule.Measure(Size.Infinity);
            Minimize.Measure(new Size(48, 48));
            double capsuleWidth = Math.Min(FullWidth, Capsule.DesiredSize.Width);
            return new Size(FullWidth + (capsuleWidth - FullWidth) * Fold,
                FullHeight + (48 - FullHeight) * Fold);
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            Full.Arrange(new Rect(0, 0, FullWidth, FullHeight));
            Capsule.Arrange(new Rect(0, 0, Math.Min(FullWidth, Capsule.DesiredSize.Width), 48));
            Minimize.Arrange(new Rect(FullWidth - 52, 0, 48, 48));
            return finalSize;
        }
    }
}
