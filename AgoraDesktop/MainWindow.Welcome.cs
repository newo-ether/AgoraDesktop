using System;
using System.Collections.Generic;
using System.Text;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private static bool _welcomeTyped;
    private bool _welcomeShown;
    private FrameTimer? _welcomeMotion;
    private readonly List<(Run Glyph, double Delay)> _welcomeGlyphs = new();
    private readonly ScaleTransform _welcomeScale = new(1, 1);

    private void InitializeWelcome()
    {
        Welcome.RenderTransformOrigin = RelativePoint.Center;
        Welcome.RenderTransform = _welcomeScale;
        Avalonia.Automation.AutomationProperties.SetName(Welcome, "Agora WebUI");
        Closed += (_, _) => _welcomeMotion?.Stop();
    }

    private void SetWelcomeVisible(bool visible)
    {
        Welcome.IsVisible = visible;
        if (_welcomeShown == visible) return;
        _welcomeShown = visible;
        _welcomeMotion?.Stop();
        if (!visible) return;
        bool typing = !ReducedMotion && !_welcomeTyped;
        _welcomeTyped = true;
        _welcomeGlyphs.Clear();
        WelcomeText.Text = null;
        WelcomeText.Inlines!.Clear();
        int index = 0;
        foreach (var rune in "Agora WebUI".EnumerateRunes())
        {
            var glyph = new Run(rune.ToString());
            _welcomeGlyphs.Add((glyph, ++index * 100));
            WelcomeText.Inlines.Add(glyph);
        }
        var started = DateTime.UtcNow;
        var fade = MotionClock.Standard;
        var scale = MotionClock.Bezier(.2, .8, .2, 1);
        bool reduced = ReducedMotion;
        void Draw(double elapsed)
        {
            Welcome.Opacity = fade.Ease(Math.Min(1, elapsed / 500));
            _welcomeScale.ScaleX = _welcomeScale.ScaleY = reduced ? 1 : .6 + .4 * scale.Ease(Math.Min(1, elapsed / 700));
            foreach (var (glyph, delay) in _welcomeGlyphs)
            {
                double alpha = !typing ? 1 : elapsed < delay ? 0 : .16 + .84 * Math.Min(1, (elapsed - delay) / 420);
                glyph.Foreground = new SolidColorBrush(((ISolidColorBrush)WelcomeText.Foreground!).Color, alpha);
            }
        }
        Draw(0);
        _welcomeMotion = new FrameTimer(this, () =>
        {
            double elapsed = (DateTime.UtcNow - started).TotalMilliseconds;
            Draw(elapsed);
            if (elapsed < (typing ? index * 100 + 420 : 700)) return;
            _welcomeMotion?.Stop();
            foreach (var (glyph, _) in _welcomeGlyphs) glyph.ClearValue(TextElement.ForegroundProperty);
        });
        _welcomeMotion.Start();
    }
}
