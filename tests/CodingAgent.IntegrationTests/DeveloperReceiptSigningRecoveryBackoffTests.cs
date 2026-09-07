using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperReceiptSigningRecoveryBackoffTests
{
    [Fact]
    public void Delay_DoublesAndPositiveJitterNeverRetriesEarly()
    {
        var samples = new Queue<double>([0, 1, 1]);
        var backoff = new DeveloperReceiptSigningRecoveryBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(500),
            jitterRatio: 0.2,
            nextRandomDouble: () => samples.Dequeue());

        Assert.Equal(TimeSpan.FromMilliseconds(100), backoff.GetDelay(1));
        Assert.Equal(TimeSpan.FromMilliseconds(240), backoff.GetDelay(2));
        Assert.Equal(TimeSpan.FromMilliseconds(480), backoff.GetDelay(3));
    }

    [Fact]
    public void Delay_IsCappedAndRejectsNonPositiveAttempt()
    {
        var backoff = new DeveloperReceiptSigningRecoveryBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(250),
            jitterRatio: 0);

        Assert.Equal(TimeSpan.FromMilliseconds(250), backoff.GetDelay(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.GetDelay(0));
    }
}
