namespace Agora.Execution;

// Mirrors Android GenerationThoughtTiming: sums only observed reasoning spans and keeps the
// running span timestamp so a streaming UI timer resumes from the generation clock instead of
// restarting on every snapshot.
internal sealed class GenerationThoughtTiming(Func<long>? nowMs = null)
{
    private readonly Func<long> nowMs = nowMs ?? (() => Environment.TickCount64);
    private long cumulativeDurationMs;
    private long? currentStartedAtMs;

    public long CurrentDurationMs { get; private set; }
    public long? TotalDurationMs { get; private set; }

    /// <summary>True while a thought span is running and only then may a live UI timer count up.</summary>
    public bool IsRunning => currentStartedAtMs.HasValue;

    public void EnsureStarted()
    {
        if (currentStartedAtMs is null) currentStartedAtMs = nowMs();
    }

    /// <summary>
    /// The duration to publish for the currently streaming thought. A running span always yields a
    /// positive value so the live card can count up from the first chunk; a clock that steps
    /// backwards clamps to the already accumulated time instead of reporting an unknown duration.
    /// </summary>
    public long? LiveDurationMs()
    {
        long? startedAt = currentStartedAtMs;
        long liveElapsed = startedAt.HasValue ? Math.Max(0L, nowMs() - startedAt.Value) : 0L;
        long totalDuration = CurrentDurationMs + liveElapsed;
        return startedAt.HasValue ? Math.Max(1L, totalDuration)
            : totalDuration > 0L ? totalDuration : null;
    }

    public void FinishCurrent()
    {
        if (currentStartedAtMs is not long startedAt) return;
        long elapsed = nowMs() - startedAt;
        if (elapsed > 0L)
        {
            cumulativeDurationMs += elapsed;
            CurrentDurationMs += elapsed;
            TotalDurationMs = cumulativeDurationMs;
        }
        currentStartedAtMs = null;
    }

    public void ResetCurrentDuration() => CurrentDurationMs = 0L;

    public void Reset()
    {
        cumulativeDurationMs = 0L;
        CurrentDurationMs = 0L;
        TotalDurationMs = null;
        currentStartedAtMs = null;
    }

    public void AdoptTotalDuration(long? durationMs)
    {
        TotalDurationMs = durationMs;
        cumulativeDurationMs = durationMs is > 0 ? durationMs.Value : 0L;
    }
}
