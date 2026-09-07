namespace CodingAgent.Api.Jobs;

/// <summary>
/// Computes a persisted exponential source-lease recovery delay. Jitter is positive-only so a
/// retry is never made earlier than the configured base delay.
/// </summary>
internal sealed class SourceLeaseRecoveryBackoff
{
    private const int MaximumExponent = 30;

    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maximumDelay;
    private readonly double _jitterRatio;
    private readonly Func<double> _nextRandomDouble;

    public SourceLeaseRecoveryBackoff(
        TimeSpan initialDelay,
        TimeSpan maximumDelay,
        double jitterRatio,
        Func<double>? nextRandomDouble = null)
    {
        if (initialDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialDelay), "Initial delay must be positive.");
        if (maximumDelay < initialDelay)
            throw new ArgumentOutOfRangeException(nameof(maximumDelay), "Maximum delay cannot be shorter than the initial delay.");
        if (!double.IsFinite(jitterRatio) || jitterRatio is < 0 or > 0.5)
            throw new ArgumentOutOfRangeException(nameof(jitterRatio), "Jitter ratio must be between 0 and 0.5.");

        _initialDelay = initialDelay;
        _maximumDelay = maximumDelay;
        _jitterRatio = jitterRatio;
        _nextRandomDouble = nextRandomDouble ?? Random.Shared.NextDouble;
    }

    public TimeSpan GetDelay(int recoveryAttempt)
    {
        if (recoveryAttempt <= 0)
            throw new ArgumentOutOfRangeException(nameof(recoveryAttempt), "Recovery attempt must be positive.");

        var exponent = Math.Min(recoveryAttempt - 1, MaximumExponent);
        var exponentialTicks = _initialDelay.Ticks * Math.Pow(2, exponent);
        var cappedTicks = Math.Min(_maximumDelay.Ticks, exponentialTicks);
        var baseDelay = TimeSpan.FromTicks((long)cappedTicks);
        if (_jitterRatio == 0)
            return baseDelay;

        var sample = _nextRandomDouble();
        if (!double.IsFinite(sample))
            sample = 0.5;
        sample = Math.Clamp(sample, 0, 1);

        var maximumAdditionalTicks = Math.Min(
            baseDelay.Ticks * _jitterRatio,
            (double)(_maximumDelay.Ticks - baseDelay.Ticks));
        var additionalTicks = (long)Math.Floor(maximumAdditionalTicks * sample);
        return TimeSpan.FromTicks(baseDelay.Ticks + additionalTicks);
    }
}
