using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _welcomeTyped, _welcomeShown;
    private FrameTimer? _welcomeMotion;

    private void InitializeWelcome() => Closed += (_, _) => _welcomeMotion?.Stop();

    private void UpdateWelcomeLanguage()
    {
        _welcomeMotion?.Stop();
        _welcomeMotion = null;
        string text = UiText.Get("Welcome to Agora.");
        AutomationProperties.SetName(Welcome, text);
        WelcomeText.Inlines!.Clear();
        WelcomeText.Text = text;
    }

    private void SetWelcomeVisible(bool visible)
    {
        Welcome.IsVisible = visible;
        if (_welcomeShown == visible) return;
        _welcomeShown = visible;
        UpdateWelcomeLanguage();
        if (!visible || _welcomeTyped) return;
        _welcomeTyped = true;
        if (ReducedMotion || WelcomeText.Foreground is not ISolidColorBrush ink) return;

        // Compose TEXT_GRADIENT reserves the full line, then fades in each code point.
        string text = WelcomeText.Text!;
        WelcomeText.Text = null;
        var brushes = new List<SolidColorBrush>();
        foreach (var rune in text.EnumerateRunes())
        {
            var brush = new SolidColorBrush(ink.Color, 0);
            brushes.Add(brush);
            WelcomeText.Inlines!.Add(new Run(rune.ToString()) { Foreground = brush });
        }
        long started = Stopwatch.GetTimestamp();
        _welcomeMotion = new FrameTimer(this, () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            for (int i = 0; i < brushes.Count; i++)
            {
                double age = elapsed - (i + 1) * 100;
                if (age < 0) break;
                brushes[i].Opacity = .16 + .84 * System.Math.Min(1, age / 420);
            }
            if (elapsed >= brushes.Count * 100 + 420) UpdateWelcomeLanguage();
        });
        _welcomeMotion.Start();
    }
}
