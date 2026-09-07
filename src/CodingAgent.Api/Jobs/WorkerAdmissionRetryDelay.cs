namespace CodingAgent.Api.Jobs;

/// <summary>
/// Adds bounded positive jitter to runtime-admission retries. The gate-provided delay remains the
/// minimum so a retry never races an admission cache that is intentionally still fresh.
/// </summary>
internal sealed class WorkerAdmissionRetryDelay
{
    private readonly double _jitterRatio;
    private readonly Func<double> _nextRandomDouble;

    public WorkerAdmissionRetryDelay(
        double jitterRatio,
        Func<double>? nextRandomDouble = null)
    {
        if (!double.IsFinite(jitterRatio) || jitterRatio is < 0 or > 0.5)
        {
            throw new ArgumentOutOfRangeException(
                nameof(jitterRatio),
                "Jitter ratio must be between 0 and 0.5.");
        }

        _jitterRatio = jitterRatio;
        _nextRandomDouble = nextRandomDouble ?? Random.Shared.NextDouble;
    }

    public TimeSpan Apply(TimeSpan minimumDelay)
    {
        if (minimumDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minimumDelay), "Minimum delay must be positive.");
        if (_jitterRatio == 0)
            return minimumDelay;

        var sample = _nextRandomDouble();
        if (!double.IsFinite(sample))
            sample = 0.5;
        sample = Math.Clamp(sample, 0, 1);

        var availableTicks = TimeSpan.MaxValue.Ticks - minimumDelay.Ticks;
        var maximumAdditionalTicks = Math.Min(
            minimumDelay.Ticks * _jitterRatio,
            (double)availableTicks);
        var additionalTicks = (long)Math.Floor(maximumAdditionalTicks * sample);
        return TimeSpan.FromTicks(minimumDelay.Ticks + additionalTicks);
    }
}
