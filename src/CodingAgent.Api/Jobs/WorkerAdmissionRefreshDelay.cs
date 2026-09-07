namespace CodingAgent.Api.Jobs;

/// <summary>
/// Shortens runtime-admission cache refresh intervals by a bounded random amount. The configured
/// interval remains the maximum staleness bound, so jitter can spread refresh work without delaying
/// drift detection.
/// </summary>
internal sealed class WorkerAdmissionRefreshDelay
{
    private readonly double _jitterRatio;
    private readonly Func<double> _nextRandomDouble;

    public WorkerAdmissionRefreshDelay(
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

    public TimeSpan Apply(TimeSpan maximumDelay)
    {
        if (maximumDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumDelay), "Maximum delay must be positive.");
        if (_jitterRatio == 0)
            return maximumDelay;

        var sample = _nextRandomDouble();
        if (!double.IsFinite(sample))
            sample = 0.5;
        sample = Math.Clamp(sample, 0, 1);

        var maximumReductionTicks = maximumDelay.Ticks * _jitterRatio;
        var reductionTicks = (long)Math.Floor(maximumReductionTicks * sample);
        return TimeSpan.FromTicks(Math.Max(1, maximumDelay.Ticks - reductionTicks));
    }
}
