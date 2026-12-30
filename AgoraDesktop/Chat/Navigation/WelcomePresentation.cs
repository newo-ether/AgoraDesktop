using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class WelcomePresentation(Window host, Border welcome, TextBlock label, Func<bool> reduced) : IDisposable
{
    private bool typed, shown;
    private FrameTimer? motion;

    public void Dispose() => motion?.Stop();

    internal void UpdateLanguage()
    {
        motion?.Stop();
        motion = null;
        string text = UiText.Get("Welcome to Agora.");
        AutomationProperties.SetName(welcome, text);
        label.Inlines!.Clear();
        label.Text = text;
    }

    internal void Show(bool visible)
    {
        welcome.IsVisible = visible;
        if (shown == visible) return;
        shown = visible;
        UpdateLanguage();
        if (!visible || typed) return;
        typed = true;
        if (reduced() || label.Foreground is not ISolidColorBrush ink) return;

        // Compose TEXT_GRADIENT reserves the full line, then fades in each code point.
        string text = label.Text!;
        label.Text = null;
        var brushes = new List<SolidColorBrush>();
        foreach (var rune in text.EnumerateRunes())
        {
            var brush = new SolidColorBrush(ink.Color, 0);
            brushes.Add(brush);
            label.Inlines!.Add(new Run(rune.ToString()) { Foreground = brush });
        }
        long started = Stopwatch.GetTimestamp();
        motion = new FrameTimer(host, () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            for (int i = 0; i < brushes.Count; i++)
            {
                double age = elapsed - (i + 1) * 100;
                if (age < 0) break;
                brushes[i].Opacity = .16 + .84 * System.Math.Min(1, age / 420);
            }
            if (elapsed >= brushes.Count * 100 + 420) UpdateLanguage();
        });
        motion.Start();
    }
}
