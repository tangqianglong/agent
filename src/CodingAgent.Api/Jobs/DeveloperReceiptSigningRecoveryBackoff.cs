namespace CodingAgent.Api.Jobs;

/// <summary>
/// Computes the persisted, positive-jitter delay for transient Developer receipt signing recovery.
/// It shares the source-lease recovery algorithm so neither recovery path can retry earlier than
/// its configured base delay.
/// </summary>
internal sealed class DeveloperReceiptSigningRecoveryBackoff
{
    private readonly SourceLeaseRecoveryBackoff _inner;

    public DeveloperReceiptSigningRecoveryBackoff(
        TimeSpan initialDelay,
        TimeSpan maximumDelay,
        double jitterRatio,
        Func<double>? nextRandomDouble = null)
    {
        _inner = new SourceLeaseRecoveryBackoff(
            initialDelay,
            maximumDelay,
            jitterRatio,
            nextRandomDouble);
    }

    public TimeSpan GetDelay(int recoveryAttempt) => _inner.GetDelay(recoveryAttempt);
}
