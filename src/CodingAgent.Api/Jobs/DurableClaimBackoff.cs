namespace CodingAgent.Api.Jobs;

/// <summary>
/// Per-worker retry state for durable SQL claim operations. Successful SQL calls reset the failure
/// sequence; empty queues use the ordinary poll cadence with jitter and do not count as failures.
/// </summary>
internal sealed class DurableClaimBackoff
{
    private const int MaximumExponent = 30;

    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _maximumFailureBackoff;
    private readonly double _jitterRatio;
    private readonly Func<double> _nextRandomDouble;
    private int _consecutiveFailures;

    public DurableClaimBackoff(
        TimeSpan pollInterval,
        TimeSpan maximumFailureBackoff,
        double jitterRatio,
        Func<double>? nextRandomDouble = null)
    {
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
        if (maximumFailureBackoff < pollInterval)
            throw new ArgumentOutOfRangeException(nameof(maximumFailureBackoff), "Maximum backoff cannot be shorter than the poll interval.");
        if (!double.IsFinite(jitterRatio) || jitterRatio is < 0 or > 0.5)
            throw new ArgumentOutOfRangeException(nameof(jitterRatio), "Jitter ratio must be between 0 and 0.5.");

        _pollInterval = pollInterval;
        _maximumFailureBackoff = maximumFailureBackoff;
        _jitterRatio = jitterRatio;
        _nextRandomDouble = nextRandomDouble ?? Random.Shared.NextDouble;
    }

    public int ConsecutiveFailures => _consecutiveFailures;

    public TimeSpan GetIdleDelay() => ApplyJitter(_pollInterval);

    public TimeSpan GetNextFailureDelay()
    {
        if (_consecutiveFailures < int.MaxValue)
            _consecutiveFailures++;

        var exponent = Math.Min(_consecutiveFailures - 1, MaximumExponent);
        var exponentialMilliseconds = _pollInterval.TotalMilliseconds * Math.Pow(2, exponent);
        var cappedMilliseconds = Math.Min(_maximumFailureBackoff.TotalMilliseconds, exponentialMilliseconds);
        return ApplyJitter(TimeSpan.FromMilliseconds(cappedMilliseconds));
    }

    public void Reset() => _consecutiveFailures = 0;

    private TimeSpan ApplyJitter(TimeSpan delay)
    {
        if (_jitterRatio == 0)
            return delay;

        var sample = _nextRandomDouble();
        if (!double.IsFinite(sample))
            sample = 0.5;
        sample = Math.Clamp(sample, 0, 1);

        var multiplier = 1 - _jitterRatio + (2 * _jitterRatio * sample);
        var milliseconds = Math.Clamp(
            delay.TotalMilliseconds * multiplier,
            1,
            _maximumFailureBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
