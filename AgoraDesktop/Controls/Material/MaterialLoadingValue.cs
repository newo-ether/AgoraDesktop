using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

// SettingsStatsComponents.kt StatsLoadingValue: a figure that has not arrived yet cross-fades
// with the solid shimmer capsule instead of snapping between them, so a refresh swaps the
// value over one 200 ms FastOutSlowIn fade. Reduced motion snaps both layers, and a control
// that is not attached yet lands on its target state instead of fading from nowhere.
internal sealed class MaterialLoadingValue : CrossfadeSurface
{
    private const double FadeMilliseconds = 200;
    private readonly TextBlock text;
    private readonly Control capsule;
    private readonly bool reduced;
    private readonly FrameTimer? motion;
    private bool loading;
    private long started;
    private double textFrom, textTo, blockFrom, blockTo;

    public bool IsLoading => loading;

    public MaterialLoadingValue(TextBlock text, double placeholderWidth, double placeholderHeight,
        bool loading, bool reduced, string? placeholderName = null,
        HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        this.text = text;
        this.loading = loading;
        this.reduced = reduced;
        text.VerticalAlignment = VerticalAlignment.Center;
        capsule = MaterialShimmer.Placeholder(placeholderWidth, placeholderHeight, reduced, placeholderName);
        text.HorizontalAlignment = capsule.HorizontalAlignment = alignment;
        capsule.VerticalAlignment = VerticalAlignment.Center;
        textTo = loading ? 0 : 1;
        blockTo = loading ? 1 : 0;
        Snap();
        Child = new Panel { Children = { text, capsule } };
        if (reduced) return;
        motion = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void Update(string value, bool loading)
    {
        text.Text = value;
        if (this.loading == loading) return;
        this.loading = loading;
        textTo = loading ? 0 : 1;
        blockTo = loading ? 1 : 0;
        if (reduced || TopLevel.GetTopLevel(this) is null)
        {
            Finish();
            return;
        }
        capsule.IsVisible = true;
        textFrom = text.Opacity;
        blockFrom = capsule.Opacity;
        started = Stopwatch.GetTimestamp();
        motion!.Start();
    }

    private void Tick()
    {
        if (started == 0) { motion!.Stop(); return; }
        double elapsed = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / FadeMilliseconds);
        double eased = MotionClock.Standard.Ease(elapsed);
        text.Opacity = textFrom + (textTo - textFrom) * eased;
        capsule.Opacity = blockFrom + (blockTo - blockFrom) * eased;
        if (elapsed < 1) return;
        Finish();
    }

    private void Finish()
    {
        started = 0;
        motion?.Stop();
        Snap();
    }

    private void Snap()
    {
        text.Opacity = textTo;
        capsule.Opacity = blockTo;
        capsule.IsVisible = loading;
    }
}
