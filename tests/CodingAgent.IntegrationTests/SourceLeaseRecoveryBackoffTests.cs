using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class SourceLeaseRecoveryBackoffTests
{
    [Fact]
    public void Delay_DoublesFromFirstAttemptUntilConfiguredCap()
    {
        var backoff = new SourceLeaseRecoveryBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(500),
            jitterRatio: 0);

        Assert.Equal(TimeSpan.FromMilliseconds(100), backoff.GetDelay(1));
        Assert.Equal(TimeSpan.FromMilliseconds(200), backoff.GetDelay(2));
        Assert.Equal(TimeSpan.FromMilliseconds(400), backoff.GetDelay(3));
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.GetDelay(4));
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.GetDelay(100));
    }

    [Fact]
    public void PositiveJitter_NeverRetriesEarlyAndNeverExceedsCap()
    {
        var samples = new Queue<double>([0, 1, 1]);
        var backoff = new SourceLeaseRecoveryBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(250),
            jitterRatio: 0.2,
            nextRandomDouble: () => samples.Dequeue());

        Assert.Equal(TimeSpan.FromMilliseconds(100), backoff.GetDelay(1));
        Assert.Equal(TimeSpan.FromMilliseconds(240), backoff.GetDelay(2));
        Assert.Equal(TimeSpan.FromMilliseconds(250), backoff.GetDelay(3));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteRandomSample_FallsBackToBoundedDeterministicValue(double sample)
    {
        var backoff = new SourceLeaseRecoveryBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(1),
            jitterRatio: 0.2,
            nextRandomDouble: () => sample);

        Assert.Equal(TimeSpan.FromMilliseconds(110), backoff.GetDelay(1));
    }

    [Fact]
    public void NonPositiveAttempt_IsRejected()
    {
        var backoff = new SourceLeaseRecoveryBackoff(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            jitterRatio: 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.GetDelay(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.GetDelay(-1));
    }
}
